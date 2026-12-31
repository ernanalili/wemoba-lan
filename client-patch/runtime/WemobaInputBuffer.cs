using MAMI_Logic;
using MAMI_Logic.SkillLS;
using Moba;
using Moba.Skill;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    // Local input only. Never retain a pooled BattleInput or an authoritative actor/skill.
    internal static class WemobaInputBuffer
    {
        private const string PrefEnabledKey = "Wemoba_InputBuffer_Enabled_v1";
        private const string PrefWindowMsKey = "Wemoba_InputBuffer_WindowMs_v1";
        private static int _enabled = -1;
        private static int _windowMs = -1;

        internal static bool Enabled
        {
            get
            {
                if (_enabled < 0) _enabled = PlayerPrefs.GetInt(PrefEnabledKey, 1) == 1 ? 1 : 0;
                return _enabled != 0;
            }
            set
            {
                _enabled = value ? 1 : 0;
                if (!value) Clear("disabled");
                PlayerPrefs.SetInt(PrefEnabledKey, _enabled);
            }
        }

        internal static int BufferWindowMs
        {
            get
            {
                if (_windowMs < 0) _windowMs = ClampWindow(PlayerPrefs.GetInt(PrefWindowMsKey, 180));
                return _windowMs;
            }
            set
            {
                _windowMs = ClampWindow(value);
                if (_windowMs == 0) Clear("disabled");
                PlayerPrefs.SetInt(PrefWindowMsKey, _windowMs);
            }
        }

        internal static bool IsEnabled
        {
            get { return Enabled && BufferWindowMs > 0; }
        }

        internal static string Label
        {
            get { return IsEnabled ? "技能缓冲:" + BufferWindowMs + "ms" : "技能缓冲:关闭"; }
        }

        internal static void Cycle()
        {
            int next = !IsEnabled ? 180 : BufferWindowMs == 180 ? 120 : 0;
            BufferWindowMs = next;
            Enabled = next != 0;
            PlayerPrefs.Save();
        }

        private static int ClampWindow(int ms)
        {
            return ms == 0 ? 0 : Mathf.Clamp(ms, 60, 240);
        }

        private enum BufferSource : byte
        {
            None, PendingRelease, UiRejectedSkill, LogicBlockedSkill, NormalAttackTap
        }

        private struct BufferedCommand
        {
            internal BufferSource Source;
            internal int ActorId, SkillId, FingerIndex;
            internal bool IsManual, WasControlled;
            internal float DragThreshold, WheelRadius;
            internal float PressTime, OuterRadius, CancelGrace;
            internal int CancelMode;
            internal SkillRecognize DirectDrag;
            internal Vector2 WheelCenter;
            internal LogicVector3 Pos, Dir;
            internal WemobaFlashIntent.Frozen Frozen;
            internal float EnqueueTime;
            internal int EnqueueFrame, RestCd, Charges;
        }

        private static BufferedCommand _slot;
        private static int _lastDispatchedSkillId, _lastDispatchedFrame;
        private static int _offlineStart;
        internal static bool InFingerEvent { get; private set; }

        internal static void Clear(string reason)
        {
            _slot = new BufferedCommand();
        }

        internal static void ResetForBattle()
        {
            Clear("battle");
            WemobaFlashIntent.Reset();
            WemobaCastContinuation.Reset();
            InFingerEvent = false;
            _offlineStart = -1;
            _lastDispatchedSkillId = 0;
            _lastDispatchedFrame = -1;
        }

        private static BattleActor ActiveOwner()
        {
            BattleDriver driver = BattleDriver.Instance;
            if (IsEnabled && !WemobaCustomHudLayout.Editing && !WemobaLanSession.IsReplayMode &&
                driver != null && driver.CurrentInputCollection != null && !driver.IsPause() && !driver.IsBattleFinished() &&
                driver.CurrentBattle != null && !driver.CurrentBattle.CheckRunningComplete() &&
                !driver.CurrentBattle.IsGuideMode() && !BattleUitls.IsArenaMode() &&
                !(WemobaLanSession.IsOnlineGame && WemobaLanSession.MatchEndReported))
            {
                BattleActor actor = BattleUitls.GetOwnerControlledActor();
                if (actor != null && !actor.IsInvalid && actor.actorInfo != null && !actor.actorInfo.IsDead() &&
                    actor.OwnerBattle == driver.CurrentBattle && actor.m_AISystem != null && actor.m_AISystem.IsEnableCmd() &&
                    actor.behavior.logicMovement.state != null && !actor.m_BuffCtrlEffect.IsInStory())
                    return actor;
            }
            Clear("inactive");
            return null;
        }

        // FindSkillById resolves the group's CURRENT variant even when passed the previous ID.
        private static MobaSkill EligibleSkill(BattleActor actor, int id)
        {
            MobaSkill skill = actor.behavior.FindSkillById(id);
            if (skill == null || skill.skillData.iSkillId != id || skill.IsPlaying() || skill.IsPassive()) return null;
            MobaSkillData data = skill.skillData;
            // Purification runs in ProcessAnyTimeSkill before command rejection.
            if (data.targetType == MobaSkillData.TargetType.AdjustDir || data.targetType == MobaSkillData.TargetType.Friend ||
                data.targetType == MobaSkillData.TargetType.EnemyHeroIcon || skill.CanCastAnyTime()) return null;
            // Summoner skills are granted separately from learned hero spells (MobaSkill.PreClick).
            if (!skill.IsNormalSkill() && !CapIndexCheck.IsSummonerSkill(data.iCapIndex) &&
                actor.actorInfo.RoleData.GetSpellLevelCap(data.iCapIndex) == 0) return null;
            int maxCdFrames = (BufferWindowMs * 15 + 999) / 1000;
            if (skill.iRestCoolDownFrames > maxCdFrames ||
                !actor.OwnerBattle.GetBattleSkillPtSystem().IsSkillUnlock(actor.actorInfo, data.iCapIndex / 10) ||
                !skill.mConsume.IsEnough()) return null;
            return skill;
        }

        private static int Charges(BattleActor actor, MobaSkill skill)
        {
            switch (skill.skillData.consumeType)
            {
                case SkillConsumeType.SCT_CUPID_LOVE: return actor.love;
                case SkillConsumeType.SCT_ENERGE: return actor.mEnergy.mValue;
                default: return 0;
            }
        }

        private static bool Controlled(BattleActor actor, MobaSkill skill)
        {
            return actor.m_BuffCtrlEffect.IsInDebuff() || !actor.mAutoCtrl.IsAICanUICmd() ||
                actor.actorInfo.attrib.GetState(ActorStateType.EPSI_CAN_NOT_SPELL_ATTACK) ||
                actor.mTomatoMgr.HasTomato(Moba.Tomato.TomatoDef.Silence) ||
                (skill.IsNormalSkill() && actor.m_BuffCtrlEffect.IsNoNormalAttInDebuff());
        }

        private static bool Blocked(BattleActor actor, MobaSkill skill, out bool hookFlash)
        {
            hookFlash = false;
            if (skill.skillData.iSkillId == LanHooks.FlashId)
            {
                LogicState current = actor.behavior.logicMovement.state;
                SkillFlow source;
                LanHooks.HookFlash phase = LanHooks.HookWindow(actor,out source);
                if (phase == LanHooks.HookFlash.Denied) return true;
                hookFlash = phase != LanHooks.HookFlash.None;
                if (hookFlash) return false;
                if (source != null && WemobaFlashPolicy.Tier(source.skillData.iSkillId) == WemobaFlashPolicy.C)
                    return skill.iRestCoolDownFrames > 0;
                if (actor.mSkillState.bInSkillMove) return true;
                if (LanHooks.FlashComboWindow(current)) return skill.iRestCoolDownFrames > 0;
                if (current.stateId == ActorStateId.RunAttack) return true;
                if (source != null && !source.skill.IsNormalSkill() && current.GetSkillLSMethod().IsInQianYao())
                    return true;
            }
            if (skill.skillData.iSkillId == WemobaHeroFixes.StasisId) return !WemobaHeroFixes.CanStasis(skill);
            if (skill.skillData.iSkillId == WemobaHeroFixes.SmiteId) return !WemobaHeroFixes.SmiteWindow(skill) || !WemobaHeroFixes.CanSmite(skill);
            if (skill.iRestCoolDownFrames > 0 || (skill.skillData.StatusChange == 0 &&
                actor.mCommCD.IsInCDByCapIndex(skill.skillData.iCapIndex))) return true;
            // CmdPre handles direct casts before the windup and RunAttack checks.
            if (skill.IsDirectCast() || skill.IsHpSkill()) return false;
            LogicState state = actor.behavior.logicMovement.state;
            // The existing CmdPre hook already consumes targeted summoners in RunAttack.
            if (state.stateId == ActorStateId.RunAttack) return !CapIndexCheck.IsSummonerSkill(skill.skillData.iCapIndex);
            if (state.stateId != ActorStateId.Attacking) return false;
            OpMethod op = state.GetSkillLSMethod();
            return op != null && !op.CanTurnDir() && op.IsSkillFlowValid() && op.IsInQianYao() && !op.IsPlayNomalSkill();
        }

        private static void Capture(BattleActor actor, MobaSkill skill, BufferSource source, int finger,
            bool manual, LogicVector3 pos, LogicVector3 dir)
        {
            int frame = actor.OwnerBattle.FrameCount;
            int id = skill.skillData.iSkillId;
            if (id == _lastDispatchedSkillId && frame - _lastDispatchedFrame < 2) return;
            bool controlled = Controlled(actor, skill);
            bool hookFlash;
            if (!controlled && !Blocked(actor, skill, out hookFlash)) return;

            _slot.ActorId = actor.ActorId;
            _slot.SkillId = id;
            _slot.FingerIndex = finger;
            _slot.IsManual = manual;
            _slot.Pos = pos;
            _slot.Dir = dir;
            if (id == LanHooks.FlashId)
                _slot.Frozen = source == BufferSource.LogicBlockedSkill
                    ? new WemobaFlashIntent.Frozen { Manual = manual, Direction = dir }
                    : WemobaFlashIntent.Capture(actor, manual, dir);
            _slot.WasControlled = controlled;
            _slot.RestCd = skill.iRestCoolDownFrames;
            _slot.Charges = Charges(actor, skill);
            if (source == BufferSource.PendingRelease) _slot.Source = source;
            else Arm(source, frame);
        }

        private static void Arm(BufferSource source, int frame)
        {
            _slot.Source = source;
            _slot.EnqueueTime = Time.realtimeSinceStartup;
            _slot.EnqueueFrame = frame;
        }

        // Native SkillCanCast already ran NGUI's allocating RaycastAll. Reuse its top hit
        // and verify the current finger against the collider without a second scene query.
        private static bool Hit(SkillFingerGestureBaseUI rec, Transform hit)
        {
            if (rec == null || !rec.enabled || !rec.enable || rec.GestureIndex != -1 ||
                !rec.gameObject.activeInHierarchy || rec.skillItem == null || !hit.IsChildOf(rec.skillItem.transform)) return false;
            PlaySkill play = rec.skillItem.GetComponent(typeof(PlaySkill)) as PlaySkill;
            return play != null && play.m_SkillSprite != null && hit.IsChildOf(play.m_SkillSprite.transform);
        }

        private static SkillFingerGestureBaseUI RejectedSkill(Vector2 position)
        {
            GameObject hovered = UICamera.hoveredObject;
            if (hovered == null || hovered.collider == null || UICamera.currentCamera == null) return null;
            RaycastHit hit;
            if (!hovered.collider.Raycast(UICamera.currentCamera.ScreenPointToRay(position), out hit, Mathf.Infinity)) return null;
            Transform target = hovered.transform;
            AidSkillRecocgnize[] aids = WemobaSkillCancelFix.GetCachedAids();
            for (int i = 0; i < aids.Length; ++i)
                if (Hit(aids[i], target)) return aids[i];
            SkillRecognize[] drags = WemobaSkillCancelFix.GetCachedDragRecs();
            for (int i = 0; i < drags.Length; ++i)
                if (Hit(drags[i], target)) return drags[i];
            return null;
        }

        // BeginNormalFinger and the normal release paths also call ClearHoldNormalAttackState.
        // Those synchronous pad resets must preserve a queued skill and the tap just captured.
        internal static void OnPreFingerDown(FingerEvent e)
        {
            InFingerEvent = true;
        }

        internal static void OnPostFingerDown(FingerEvent e)
        {
            InFingerEvent = false;
            if (e != null && e.Finger != null && WemobaSkillCancelFix.OwnsFlashFinger(e.Finger.Index))
                WemobaFlashIntent.Press(e.Finger.Index);
            BattleActor actor = ActiveOwner();
            if (actor == null || e == null || e.Finger == null) return;
            int index = e.Finger.Index;
            if (WemobaSkillCancelFix.OwnsSkillFinger(index))
            {
                Clear("native_skill");
                return;
            }
            SkillFingerGestureBaseUI rec = RejectedSkill(e.Position);
            if (rec == null) return;
            int id = rec.SkillID;
            Clear("new_skill");
            MobaSkill skill = EligibleSkill(actor, id);
            if (skill == null || skill.IsNormalSkill()) return;
            MobaSkillData.TargetType type = skill.skillData.targetType;
            bool drag = id == WemobaHeroFixes.SmiteId || type == MobaSkillData.TargetType.Dir || type == MobaSkillData.TargetType.Area;
            Capture(actor, skill, drag ? BufferSource.PendingRelease : BufferSource.UiRejectedSkill,
                index, false, LogicVector3.Zero(), LogicVector3.Zero());
            if (_slot.Source != BufferSource.PendingRelease) return;
            AidSkillRecocgnize aid = rec as AidSkillRecocgnize;
            if (id == WemobaHeroFixes.SmiteId)
            {
                _slot.PressTime = Time.realtimeSinceStartup;
                _slot.CancelMode = WemobaSkillCancelFix.CancelMode;
                _slot.DirectDrag = rec as SkillRecognize;
                if (aid != null)
                {
                    _slot.OuterRadius = aid.ZoneRadius * WemobaSkillCancelFix.GetNativeOutCoe();
                    _slot.CancelGrace = aid.CancelTime / 10000f;
                }
                if (_slot.CancelMode != WemobaSkillCancelFix.CancelModeOuterOnly)
                    WemobaSkillCancelFix.PrepareRejectedZone(aid, _slot.DirectDrag);
            }
            if (aid == null) _slot.DragThreshold = ((SkillRecognize)rec).swipeTolerance;
            else
            {
                _slot.DragThreshold = type == MobaSkillData.TargetType.Dir ? aid.dirValidRange : aid.swipeTolerance;
                _slot.WheelRadius = aid.ZoneRadius;
                _slot.WheelCenter = MAMI.UIManager.Instance.uiCamera.camera.WorldToScreenPoint(aid.aidLightRing.transform.position);
            }
        }

        internal static bool PendingSmiteZone(int finger)
        {
            return _slot.Source == BufferSource.PendingRelease && _slot.FingerIndex == finger &&
                _slot.SkillId == WemobaHeroFixes.SmiteId && _slot.CancelMode != WemobaSkillCancelFix.CancelModeOuterOnly;
        }

        private static bool CancelRejectedSmite(FingerEvent e)
        {
            if (PendingSmiteZone(e.Finger.Index) && WemobaSkillCancelFix.InRejectedZone(e.Position)) return true;
            if (_slot.CancelMode == WemobaSkillCancelFix.CancelModeZoneOnly ||
                !WemobaFlashIntent.Drag(e, _slot.DragThreshold)) return false;
            if (_slot.DirectDrag != null) return _slot.DirectDrag.CheckIsOutSide(e.Position);
            if (_slot.OuterRadius <= 0f || (_slot.CancelGrace > 0f &&
                Time.realtimeSinceStartup - _slot.PressTime <= _slot.CancelGrace)) return false;
            Vector2 d = e.Position - _slot.WheelCenter;
            d.x /= VirtualScreen.xRatio;
            d.y /= VirtualScreen.yRatio;
            return d.sqrMagnitude > _slot.OuterRadius * _slot.OuterRadius;
        }

        internal static void OnPreFingerUp(FingerEvent e)
        {
            InFingerEvent = true;
            if (e != null && e.Finger != null) WemobaFlashIntent.Lift(e.Finger.Index);
            _offlineStart = !WemobaLanSession.IsOnlineGame && ActiveOwner() != null
                ? BattleDriver.Instance.CurrentInputCollection.GetCount() : -1;
        }

        internal static void OnPostFingerUp(FingerEvent e)
        {
            InFingerEvent = false;
            WemobaSkillCancelFix.EndSmiteDrag();
            WemobaFlashIntent.EndLift();
            BattleActor actor = ActiveOwner();
            if (e == null || e.Finger == null || actor == null) return;
            int index = e.Finger.Index;
            bool rejected = (_slot.Source == BufferSource.PendingRelease || _slot.Source == BufferSource.UiRejectedSkill) &&
                _slot.FingerIndex == index;
            if (WemobaSkillCancelFix.WasLastFingerCancelled(index) ||
                (rejected && (_slot.SkillId == WemobaHeroFixes.SmiteId ? CancelRejectedSmite(e)
                    : WemobaSkillCancelFix.IsRejectedReleaseInCancelZone(index, e.Position))))
            {
                Clear("cancel");
                return;
            }
            if (_offlineStart >= 0)
            {
                BattleInputCollection inputs = BattleDriver.Instance.CurrentInputCollection;
                for (int i = inputs.GetCount() - 1; i >= _offlineStart; --i)
                {
                    BattleInput input = inputs.GetAt(i);
                    if (input.cmdId != 4) continue;
                    ObserveOutgoingPlaySkill((BattleInputArgs_PlaySkill)input.args, input.mExtFriendActor);
                    return;
                }
            }
            if (rejected)
            {
                _slot.FingerIndex = -1;
                if (_slot.Source != BufferSource.PendingRelease) return;
                MobaSkill skill = EligibleSkill(actor, _slot.SkillId);
                if (skill == null || actor.ActorId != _slot.ActorId) { Clear("skill_changed"); return; }
                if (WemobaFlashIntent.Drag(e, _slot.DragThreshold))
                {
                    // Mirror the two native recognizers at the input boundary. Freeze
                    // world coordinates on lift, before the camera or caster moves.
                    Vector3 origin = actor.actorInfo.sceneObjTransform.position;
                    Vector3 point;
                    if (_slot.WheelRadius > 0f)
                    {
                        Vector2 axis = e.Position - _slot.WheelCenter;
                        axis = new Vector2(axis.x / VirtualScreen.xRatio, axis.y / VirtualScreen.yRatio);
                        int range = skill.GetAttackDistance();
                        long offset = (long)DecimalMath.FloatD3ToIntD4(axis.magnitude) * range /
                            DecimalMath.FloatD3ToIntD4(_slot.WheelRadius);
                        Vector3 dir = BattleCamera.Instance.ChangeScreenDirToWorld(axis).normalized;
                        if (_slot.SkillId == LanHooks.FlashId) _slot.Dir = LogicVector3.FromFloat(dir);
                        point = origin + dir * DecimalMath.IntD4ToFloatD3((int)System.Math.Min(offset, range));
                        _slot.Pos = SkillHandler.GetMaxPoint(LogicVector3.FromFloat(point), _slot.SkillId);
                    }
                    else
                    {
                        Ray ray = BattleCamera.Instance.camera.ScreenPointToRay(e.Position);
                        float distance;
                        if (!new Plane(Vector3.up, origin).Raycast(ray, out distance)) { Clear("off_ground"); return; }
                        point = ray.GetPoint(distance);
                        _slot.Pos = LogicVector3.FromFloat(point);
                    }
                    if (skill.skillData.targetType == MobaSkillData.TargetType.Dir &&
                        (_slot.SkillId != LanHooks.FlashId || _slot.WheelRadius <= 0f))
                    {
                        Vector3 dir = point - origin;
                        dir.y = 0f;
                        _slot.Dir = LogicVector3.FromFloat(dir.normalized);
                    }
                    _slot.IsManual = true;
                    if (_slot.WheelRadius > 0f && _slot.SkillId != LanHooks.FlashId)
                        _slot.Dir.y = LanProtocol.WheelDrag;
                    if (_slot.SkillId == LanHooks.FlashId)
                        _slot.Frozen = WemobaFlashIntent.Capture(actor, true, _slot.Dir);
                }
                Arm(BufferSource.UiRejectedSkill, actor.OwnerBattle.FrameCount);
            }
        }

        internal static void ObserveOutgoingPlaySkill(BattleInputArgs_PlaySkill args, BattleActor friend)
        {
            // CmdPre saw this release before ControllerFramTick recycled its inputs.
            // Skip the tail scan even if NotifyAcceptedCast clears the slot in the meantime.
            if (!WemobaLanSession.IsOnlineGame && InFingerEvent) _offlineStart = -1;
            BattleActor actor = ActiveOwner();
            if (actor == null || friend != null) return;
            MobaSkill skill = EligibleSkill(actor, args.skillID);
            // Only the two explicit short-tap callbacks may enqueue a normal attack.
            if (skill == null || skill.IsNormalSkill()) return;
            Clear("outgoing_skill");
            Capture(actor, skill, BufferSource.LogicBlockedSkill, -1, args.bManual, args.dst, args.dir);
        }

        internal static void ObserveNormalAttackTap()
        {
            BattleActor actor = ActiveOwner();
            if (actor == null || (_slot.Source != BufferSource.None && _slot.Source != BufferSource.NormalAttackTap)) return;
            Clear("new_tap");
            MobaSkill skill = EligibleSkill(actor, actor.behavior.GetNormalSkillID());
            if (skill != null && skill.IsNormalSkill())
                Capture(actor, skill, BufferSource.NormalAttackTap, -1, false, LogicVector3.Zero(), LogicVector3.Zero());
        }

        internal static void Accept(int actorId, int skillId)
        {
            if (actorId == _slot.ActorId && skillId == _slot.SkillId) Clear("accepted_cast");
        }

        internal static void NotifyAcceptedCast(AISystem ai, CmdCastSkillParam cast)
        {
            if (_slot.Source != BufferSource.None && cast != null && cast.mobaSkill != null &&
                ai.m_Owner.ActorId == _slot.ActorId && cast.mobaSkill.skillData.iSkillId == _slot.SkillId)
                Clear("accepted_cast");
        }

        internal static void TickInBattle()
        {
            if (_slot.Source == BufferSource.None) return;
            BattleActor actor = ActiveOwner();
            if (actor == null) return;
            // A rejected directional gesture has no native release command. Its window starts on lift.
            bool pending = _slot.Source == BufferSource.PendingRelease;
            FingerGestures.Finger f = pending ? FingerGestures.GetFinger(_slot.FingerIndex) : null;
            float age = pending ? 0f : Time.realtimeSinceStartup - _slot.EnqueueTime;
            if (actor.ActorId != _slot.ActorId || age > BufferWindowMs * 0.001f ||
                (pending && (f == null || !f.IsDown)))
            {
                Clear("expired");
                return;
            }
            MobaSkill skill = EligibleSkill(actor, _slot.SkillId);
            if (skill == null || skill.iRestCoolDownFrames > _slot.RestCd || Charges(actor, skill) != _slot.Charges)
            {
                Clear("skill_changed");
                return;
            }
            // Ordinary CD countdown is expected. A rise, even below the original CD, indicates a new cast.
            _slot.RestCd = skill.iRestCoolDownFrames;
            if (Controlled(actor, skill))
            {
                if (!_slot.WasControlled) Clear("new_cc");
                return;
            }
            _slot.WasControlled = false;
            int frame = actor.OwnerBattle.FrameCount;
            bool hookFlash;
            if (pending || frame <= _slot.EnqueueFrame ||
                (_slot.Source == BufferSource.LogicBlockedSkill && age < 0.050f) || Blocked(actor, skill, out hookFlash)) return;
            string failure = string.Empty;
            if (!hookFlash && (WemobaHeroFixes.SmiteWindow(skill) ? !WemobaHeroFixes.CanSmite(skill)
                : skill.IsNormalSkill() ? !actor.m_BuffCtrlEffect.IsCanCastNormalSkill(ref failure)
                : !skill.IsDirectCast() && !actor.m_BuffCtrlEffect.IsCanCastSkill(ref failure,
                    _slot.SkillId == LanHooks.FlashId && LanHooks.FlashComboWindow(actor.behavior.logicMovement.state)))) return;

            BattleDriver driver = BattleDriver.Instance;
            BattleInput input;
            bool flash = _slot.SkillId == LanHooks.FlashId;
            WemobaFlashIntent.Replaying = flash;
            try
            {
                input = V.M.CreateSkillInput(_slot.SkillId, flash ? _slot.Frozen.Manual : _slot.IsManual,
                    _slot.Pos, flash ? _slot.Frozen.Direction : _slot.Dir, -1);
            }
            finally { WemobaFlashIntent.Replaying = false; }
            // ControllerFramTick synchronously re-enters the LAN outgoing observer.
            _lastDispatchedSkillId = _slot.SkillId;
            _lastDispatchedFrame = frame;
            Clear("dispatch");
            driver.CurrentInputCollection.Append(input);
            driver.ControllerFramTick();
        }
    }
}
