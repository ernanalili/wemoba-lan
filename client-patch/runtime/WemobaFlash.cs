using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    public static partial class LanHooks
    {
        internal const int FlashId = 9000004;
        private const int FlashRange = 70000;

        // Input side only. Match EasyJoyStickHandle's conversion before the driver drops pending movement.
        internal static void CaptureFlashDirection(BattleActor actor, BattleInputArgs_PlaySkill args)
        {
            LogicVector3 origin = actor.actorInfo.Transform.position;
            LogicVector3 dir = args.bManual ? args.dst - origin : actor.actorInfo.Transform.faceToD4;
            if (!args.bManual && BattleActorPicker.IsJoystickInUse && HudInput.inst != null &&
                HudInput.inst.easyJoystick != null)
            {
                Vector2 axis = HudInput.inst.easyJoystick.JoystickAxis;
                if (axis.sqrMagnitude > 0f)
                    dir = LogicVector3.FromFloat(BattleCamera.Instance.ChangeScreenDirToWorld(axis.normalized));
            }
            dir.y = 0;
            if (dir.x == 0 && dir.z == 0) dir = actor.actorInfo.Transform.faceToD4;
            dir.NormalizeD4();
            args.dir = dir;
        }

        private static readonly int[] FlashCos = { 10000, 9962, 9848, 9659 };
        private static readonly int[] FlashSin = { 0, 872, 1736, 2588 };

        private static LogicVector3 FlashLanding(LogicVector3 src, LogicVector3 dir)
        {
            dir.y = 0;
            dir.NormalizeD4();
            if (dir.x == 0 && dir.z == 0) return src;
            bool routeB = ShouldUseAuthoritativeNav();
            // Longest safe displacement, breaking ties by angle then fixed side.
            // Round the divisor up so truncation never puts a candidate beyond 7 m.
            LogicVector3 best = src;
            int bestDistance = 0;
            for (int i = 0; i < 7 && bestDistance < FlashRange; ++i)
            {
                int angle = (i + 1) / 2;
                int sin = (i & 1) == 0 ? -FlashSin[angle] : FlashSin[angle];
                long x = dir.x * FlashCos[angle] - dir.z * sin;
                long z = dir.z * FlashCos[angle] + dir.x * sin;
                long square = x*x + z*z;
                long length = ISqrt64Hooks(square);
                if (length*length < square) ++length;
                for (int distance = FlashRange; distance >= 5000 && distance > bestDistance; distance -= 1000)
                {
                    LogicVector3 p = src + new LogicVector3((int)(x*distance/length), 0, (int)(z*distance/length));
                    if (!routeB)
                    {
                        Vector3 pos = p.ToFloat();
                        if (!BattleDriver.Instance.CurrentBattle.mMeshMap.GetPositionAround(ref pos, .1f)) continue;
                        p = LogicVector3.FromFloat(pos);
                        long dx = p.x - src.x, dz = p.z - src.z;
                        if (dx*dx + dz*dz > (long)FlashRange*FlashRange || dx*dx + dz*dz < 25000000) continue;
                    }
                    else
                    {
                        int poly;
                        LogicVector3 hit;
                        if (!Nav.ContainsPointD4(p.x,p.z,out poly) || !ClearForHero(p.x,p.z)) continue;
                        if (Nav.ClipBuildingD4(src.x,src.z,ref p.x,ref p.z) ||
                            RaycastOnlineDynamicObstructs(src,p,out hit)) continue;
                    }
                    best = p;
                    bestDistance = distance;
                    break;
                }
            }
            return best;
        }

        public static bool FlashGesturePreClick(MobaSkill skill, bool showText, bool preCheck)
        {
            return skill.PreClick(showText, preCheck || (skill.skillData.iSkillId == FlashId &&
                FlashComboWindow(skill.owner.behavior.logicMovement.state)));
        }

        internal static bool FlashComboWindow(LogicState state)
        {
            if (state == null || (state.stateId != ActorStateId.Attacking && state.stateId != ActorStateId.RunAttack))
                return false;
            MAMI_Logic.SkillLS.OpMethod op = state.GetSkillLSMethod();
            if (op == null || !op.IsSkillFlowValid()) return false;
            SkillInfoCarrier source = op.GetSkillInfoCarrier();
            if (source == null || source.mobaSkill == null) return false;
            int group = source.mobaSkill.skillData.iSkillId / 100;
            if (state.stateId == ActorStateId.RunAttack)
            {
                switch (group)
                {
                    case 13803: case 14102: case 15203: // 棍影千叠、旋风斩、血刀风暴
                    case 18601: case 18603: case 19101: case 19102: case 20202:
                        return true;
                }
            }
            if (state.stateId != ActorStateId.Attacking || !op.IsInQianYao()) return false;
            switch (group)
            {
                case 14001: case 14003: case 14303: // 退步崩拳、天罡地裂、水之守护
                case 14602: case 14702: case 15902: // 战争践踏、雷霆一击、海皇碎击
                case 16403: case 16503: case 16902: // 镭射炮、石化照射、无畏圣盾
                    return true;
            }
            return false;
        }

        private static bool ConsumeFlash(AISystem ai, BattleInputArgs_PlaySkill args)
        {
            BattleActor actor = ai.m_Owner;
            if (!WemobaLanLockstepDriver.IsAliveForTargeting(actor) ||
                (ShouldUseAuthoritativeNav() && !WemobaLanLockstepDriver.IsInAuthoritativeLogicFrame)) return true;
            if (!IsHumanControlledOperationActor(actor)) return false;
            if (!ShouldUseAuthoritativeNav()) CaptureFlashDirection(actor, args);
            LogicState state = actor.behavior.logicMovement.state;
            bool combo = FlashComboWindow(state);
            if (!combo && state != null && state.stateId == ActorStateId.RunAttack) return true;
            LogicVector3 src = actor.actorInfo.Transform.position;
            LogicVector3 dir = args.dir;
            if (dir.x == 0 && dir.z == 0)
                dir = args.bManual ? args.dst - src : actor.actorInfo.Transform.faceToD4;
            dir.NormalizeD4();
            args.dir = dir;
            args.dst = src + dir.ProductD4(FlashRange - 500);
            if (!combo) return FlashLanding(src, args.dir) == src;

            MobaSkill flash = actor.behavior.FindSkillById(FlashId);
            string failure = string.Empty;
            if (flash == null || flash.skillData.iSkillId != FlashId || flash.iRestCoolDownFrames > 0 ||
                !actor.mAutoCtrl.IsAICanUICmd() || !ai.IsEnableCmd() || !flash.mConsume.IsEnough() ||
                actor.actorInfo.attrib.GetState(ActorStateType.EPSI_CAN_NOT_SPELL_ATTACK) ||
                !actor.mTomatoMgr.CanCastSkillEx(flash.skillData) ||
                !actor.m_BuffCtrlEffect.IsCanCastSkill(ref failure, true) ||
                !actor.OwnerBattle.GetBattleSkillPtSystem().IsSkillUnlock(actor.actorInfo, flash.skillData.iCapIndex / 10))
                return true;
            LogicVector3 landing = FlashLanding(src, args.dir);
            if (landing == src) return true;

            // Keep the live SkillLS and its facing. Only play the original two effects and flash text,
            // never the NormalAttack node or its shared-CD completion callback.
            SkillFlowMgr mgr = BattleDriver.Instance.skillFlowMgr;
            string path = actor.actorInfo.GetReplaceSkillPath(FlashId, flash.skillData.display);
            string key = path + "#combo";
            SkillFlow flow = mgr.GetCacheFlow(key);
            if (flow == null)
            {
                SkillFlowTemplate original = SkillFlowMgr.ParseTemplateByLowerName(path);
                SkillFlowTemplate effects = new SkillFlowTemplate();
                for (int i = 0; i < original.mSkillNodes.Count; ++i)
                {
                    SkillNode node = original.mSkillNodes[i];
                    if (node is EffectOnPostionNode || node is HurtNode)
                        effects.mSkillNodes.Add(node);
                }
                if (effects.mSkillNodes.Count != 3)
                    throw new System.InvalidOperationException("Unexpected Flash effect graph: " + path);
                flow = new SkillFlow(effects) { name = key };
            }
            SkillTriggerParam param = new SkillTriggerParam { skillData = flash.skillData,
                specifiedPos = landing, findTarget = SkillFindTarget.FindPosition,
                bIsSetAttackState = false, iInstId = flash.GernerateInstId() };
            SkillInfoCarrier info = SkillInfoCarrier.New().Construct();
            info.attacker = actor.actorInfo;
            info.mobaSkill = flash;
            info.iInstId = param.iInstId;
            info.playSpeed = 10000;
            SkillVarDomain domain = SkillVarDomain.New().Construct();
            domain.SetVar("Attacker", SkillVar.New().Construct(actor));
            domain.SetVar("TargetPos", SkillVar.New().Construct(landing));
            actor.behavior.TriggerSkillCasting(flash, param);
            int guid = mgr.PlayFlow(flow, info, domain);
            flow.state = SkillFlowState.Running;
            for (int i = 0; i < flow.template.mSkillNodes.Count; ++i)
                flow.ExecuteTemplateNode(flow.template.mSkillNodes[i], domain);
            flash.AddFlow(new SkillFlowHandle { flow = flow, iFlowGuid = guid });
            actor.SetActorPosition(landing);
            flash.DoSkillCD();
            flash.mConsume.DoConsume();
            actor.behavior.OnMobaSkillCasted(flash, info);
            actor.behavior.TriggerSkillCastFinished(flash, param);
            return true;
        }
    }
}
