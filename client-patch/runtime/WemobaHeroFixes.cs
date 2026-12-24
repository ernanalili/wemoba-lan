using System;
using System.Collections.Generic;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    /// <summary>
    /// Stage B [Batch H1 + H4 Header Alignment]: Deterministic hero skill/buff/skin fixes.
    /// STRICT RULES:
    /// - 100% symmetric across all online & offline clients (never reads isPlayer / local UI / Time.deltaTime)
    /// - Pure integer/enum logic (0 float non-determinism)
    /// - 0 generic MethodSpec calls (Mono 2.0 Gate 1c)
    /// </summary>
    public static class WemobaHeroFixes
    {
        // MobaResDBMeta.SkillEffectType.SET_HURT == 0 (verified from SkillPhase/DoHurtEffect)
        private const int SKILL_EFFECT_SET_HURT = 0;

        /// <summary>
        /// Batch H1 [P0 #90 吞神童子] + Audit #5 [P1-6]:
        /// When Buff 190200 (5s seal) triggers AddNewBuffOneShotLocal -> Buff 190201 (2s stun),
        /// mark Buff 190200 finished without re-entrantly mutating ActorBuffMgr.mBuffList / OnSkillCasting
        /// mid-dispatch; ActorBuffMgr::FrameTick reaps it cleanly and ApplyNewBuff skips finished buffs.
        /// </summary>
        public static void OnPostAddNewBuffOneShot(AddNewBuffOneShotLocal effect, ActorInfo target)
        {
            if (effect == null || target == null || effect.ownerBuff == null || effect.effectDesc == null)
            {
                return;
            }
            if (effect.ownerBuff.buffId == 190200 && effect.effectDesc.iIntParam1 == 190201)
            {
                Buff sealBuff = effect.ownerBuff;
                if (!sealBuff.bFinished)
                {
                    sealBuff.bFinished = true;
                }
            }
        }

        /// <summary>
        /// Audit #5 [P0-7]: Sample whether caster was ALREADY stunned/silenced before TriggerSkillCasting,
        /// so passive / delayed child sub-skills (e.g. #41 shield burst 1411001..1411004, #27 passive bomb)
        /// triggered while already under crowd-control are never falsely aborted.
        /// </summary>
        public static bool IsSkillCasterDisabledBeforeTrigger(MobaSkill skill)
        {
            if (skill == null || skill.owner == null || skill.owner.attrib == null)
            {
                return false;
            }
            ActorAttribute attr = skill.owner.attrib;
            return attr.GetState_Client((ActorStateType)5) || attr.GetState_Client((ActorStateType)4);
        }

        /// <summary>
        /// Legacy 2-arg overload kept for backwards binary/compile compatibility.
        /// </summary>
        public static bool ShouldAbortSkillAfterCastingTrigger(MobaSkill skill, SkillInfoCarrier carrier)
        {
            return ShouldAbortSkillAfterCastingTriggerV2(skill, carrier, false);
        }

        /// <summary>
        /// Batch H1 [P0 #90 吞神童子] + Audit #5 [P0-7]:
        /// Right after ActorBehavior::TriggerSkillCasting(...) inside MobaSkill::PlaySkill,
        /// abort ONLY when the caster was NOT disabled before TriggerSkillCasting and just became
        /// stunned (VERTIGO=5) or silenced (DISABLE_ALL_SKILL=4) reactively on cast start.
        /// </summary>
        public static bool ShouldAbortSkillAfterCastingTriggerV2(MobaSkill skill, SkillInfoCarrier carrier, bool wasDisabledBefore)
        {
            if (wasDisabledBefore)
            {
                return false;
            }
            if (skill == null || skill.owner == null || skill.owner.attrib == null)
            {
                return false;
            }
            if (skill.skillData != null && skill.skillData.StatusChange != 0)
            {
                // Cleanse / unstoppable self-status-change skills are allowed through
                return false;
            }
            ActorAttribute attr = skill.owner.attrib;
            bool stunned = attr.GetState_Client((ActorStateType)5);
            bool disabledSkill = attr.GetState_Client((ActorStateType)4);
            if (!stunned && !disabledSkill)
            {
                return false;
            }
            if (carrier != null)
            {
                carrier.DeleteThis();
            }
            if (skill.owner.battleActor != null && skill.skillData != null)
            {
                skill.owner.battleActor.OnFinishQianYao(skill.skillData.iSkillId);
            }
            return true;
        }

        // Verified missing SkinBuffReplaceDesc XMLs in base APK's assets/Res/skillflow.bytes (7 distinct paths / 21 rows).
        // All other 928 SkinBuffReplaceDesc XMLs exist in skillflow.bytes and MUST NOT be probe-blacklisted during
        // ResPoolNodeMgr::CollectBuff (before skillflow.bytes TextAssets are loaded into ResourceMgr.m_cachedObjectDic)!
        private static bool IsKnownMissingSkinBuffXml(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string norm = path.Trim().Replace('\\', '/').ToLowerInvariant();
            return norm == "skillflow/hero/fengbao/h_fengbao_skilla03_buff01_pifu02" ||
                   norm == "skillflow/hero/fengbao/h_fengbao_skilla03_buff01_pifu03" ||
                   norm == "skillflow/buff/h_damolangren_skilla02_buff_pifu02" ||
                   norm == "skillflow/hero/sibada/h_sibada_skilla03_buff01_pifu01" ||
                   norm == "skillflow/hero/sibada/h_sibada_skilla03_buff01_pifu02" ||
                   norm == "skillflow/hero/lianjinhuanghou/h_lianjinhuanghou_skilla01_mfbuff_pifu02" ||
                   norm == "skillflow/hero/lianjinhuanghou/h_lianjinhuanghou_skilla01_mfbuff_pifu03";
        }

        /// <summary>
        /// Batch H1 + v9.2 Skin Buff Effect Restoration:
        /// - Immediately fall back to base BuffDesc.szAction for the 7 verified missing APK skin buff XMLs
        ///   (#39 风暴天使 10392/10393, #54 沙漠狼人 10542, #62 斯巴达 10621/10622, #74 炼金皇后 10742/10743).
        /// - NEVER call SkillFlowMgr.ParseTemplate() during ResPoolNodeMgr::CollectBuff (before skillflow.bytes is loaded
        ///   into ResourceMgr.m_cachedObjectDic) and NEVER permanently cache false — otherwise all 928 valid skin buff VFX
        ///   (e.g. Lucifer Ult H_luxifa_skilla03_buff_pifu01..04) get blacklisted and stripped!
        /// </summary>
        public static string ResolveValidSkinBuffActionPath(string replacedPath, string defaultPath)
        {
            if (string.IsNullOrEmpty(replacedPath) || replacedPath == defaultPath)
            {
                return replacedPath;
            }
            if (IsKnownMissingSkinBuffXml(replacedPath))
            {
                return defaultPath;
            }
            // Only probe SkillFlowMgr at active in-battle runtime after ResCollector has loaded skillflow.bytes.
            BattleDriver drv = BattleDriver.Instance;
            if (drv == null || drv.CurrentBattle == null || drv.CurrentBattle.AccuTime <= 0)
            {
                return replacedPath;
            }
            try
            {
                if (SkillFlowMgr.ParseTemplate(replacedPath) != null)
                {
                    return replacedPath;
                }
            }
            catch
            {
            }
            return defaultPath;
        }

        /// <summary>
        /// Batch H1 + H4: Deterministic in-memory MobaSkillData hotfixes applied once per skill
        /// at the end of MobaSkillData::LoadPhaseFinishCheck().
        /// </summary>
        public static void ApplySkillDataHotfixes(MobaSkillData data)
        {
            if (data == null || data.skillPhase == null)
            {
                return;
            }
            int sid = data.iSkillId;

            // 1. #40 功夫之神 (阿宝) 大招 天罡地裂 (1400300..1400302):
            // 2nd & 3rd palms had 72%+84% AD (PVE 99%+115.5% AD) mis-entered in iMagicCoe instead of iPhyCoe!
            if (sid >= 1400300 && sid <= 1400302)
            {
                data.damageType = MobaSkillData.DamageType.Phy;
                for (int p = 0; p < data.skillPhase.Count; p++)
                {
                    List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                    if (effs == null) continue;
                    for (int e = 0; e < effs.Count; e++)
                    {
                        MobaSkillData.SkillEffect ef = effs[e];
                        if ((int)ef.effectType == SKILL_EFFECT_SET_HURT && ef.bDmgType == 0 && ef.iPhyCoe == 0 && ef.iMagicCoe > 0)
                        {
                            ef.iPhyCoe = ef.iMagicCoe;
                            ef.iMagicCoe = 0;
                            effs[e] = ef;
                        }
                    }
                }
                return;
            }
            if (sid >= 1400100 && sid <= 1400104)
            {
                data.damageType = MobaSkillData.DamageType.Phy;
                return;
            }

            // 2. #98 小丑傀儡师 大招 傀儡冲撞 (1980300..1980302):
            // Pure AP mage ult had SET_HURT.bDmgType=0 (Physical) instead of 1 (Magic).
            if (sid >= 1980300 && sid <= 1980302)
            {
                data.damageType = MobaSkillData.DamageType.Magic;
                SetAllHurtDamageType(data, 1);
                return;
            }

            // 3. #27 地精之神 被动强化普攻炸弹 & 溅射 (1273000, 1273001):
            // Pure AP mage passive bomb had bDmgType=0 (Physical) instead of 1 (Magic).
            if (sid == 1273000 || sid == 1273001)
            {
                data.damageType = MobaSkillData.DamageType.Magic;
                SetAllHurtDamageType(data, 1);
                return;
            }

            // 4. #48 双子座星皇 光耀 (1480200..204) & 黑雾 (1481200..204):
            // PVE Lv0 光耀 (1480200) had iMagicCoe=9000/iPhyCoe=0 whereas PVP Lv1..4 & 黑雾 use iPhyCoe.
            if (sid >= 1480200 && sid <= 1480204)
            {
                data.damageType = MobaSkillData.DamageType.Phy;
                if (sid == 1480200)
                {
                    for (int p = 0; p < data.skillPhase.Count; p++)
                    {
                        List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                        if (effs == null) continue;
                        for (int e = 0; e < effs.Count; e++)
                        {
                            MobaSkillData.SkillEffect ef = effs[e];
                            if ((int)ef.effectType == SKILL_EFFECT_SET_HURT && ef.bDmgType == 0 && ef.iPhyCoe == 0 && ef.iMagicCoe > 0)
                            {
                                ef.iPhyCoe = ef.iMagicCoe;
                                ef.iMagicCoe = 0;
                                effs[e] = ef;
                            }
                        }
                    }
                }
                return;
            }
            if (sid >= 1481200 && sid <= 1481204)
            {
                data.damageType = MobaSkillData.DamageType.Phy;
                return;
            }

            // 5. #90 吞神童子 印生花 (1900200..204), #91 野性之力 烈风旋杀 (1910200..204),
            //    #62 斯巴达之王 勇士之矛 (1620100..104) & 无畏冲锋 (1620200..204),
            //    #41 圣战神 旋风斩 (1411010..14):
            // Align physical header label & disable unintended random 200%+ physical skill crits (iCriCoe: 0 -> 1).
            if ((sid >= 1900200 && sid <= 1900204) ||
                (sid >= 1910200 && sid <= 1910204) ||
                (sid >= 1620100 && sid <= 1620104) ||
                (sid >= 1620200 && sid <= 1620204) ||
                (sid >= 1411010 && sid <= 1411014))
            {
                data.damageType = MobaSkillData.DamageType.Phy;
                DisableUnintendedPhysicalSkillCrit(data);
                return;
            }

            // 6. #41 圣战神 (凯文) 圣盾打击伤害子技能 (1411001..1411004):
            // All 4 levels were stuck at base damage 10 + 50% AD; restore smooth Lv1..Lv4 base scaling (40/80/120/160).
            if (sid >= 1411001 && sid <= 1411004)
            {
                data.damageType = MobaSkillData.DamageType.Phy;
                int lv = sid - 1411000; // 1..4
                int targetBaseDmg = lv * 40;
                for (int p = 0; p < data.skillPhase.Count; p++)
                {
                    List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                    if (effs == null) continue;
                    for (int e = 0; e < effs.Count; e++)
                    {
                        MobaSkillData.SkillEffect ef = effs[e];
                        if ((int)ef.effectType == SKILL_EFFECT_SET_HURT && ef.param != null && ef.param.Length > 1 && ef.param[1] == 10)
                        {
                            ef.param[1] = targetBaseDmg;
                            effs[e] = ef;
                        }
                    }
                }
                return;
            }

            // 7. #76 精武掌门 音波拳 Lv4 (1760204): iUseMode=3 -> 1 (PVP) matching Lv1..Lv3.
            if (sid == 1760204 && data.iUseMode == 3u)
            {
                data.iUseMode = 1u;
                return;
            }

            // 8. Batch H4 Death-Recap Header DamageType Alignment (zero combat math change):
            // Aligns header DamageType with actual SET_HURT.bDmgType for Batch 2/3 mismatched skills.
            if (sid == 1450000 || sid == 1450001 ||
                (sid >= 1460200 && sid <= 1460204) ||
                (sid >= 1470200 && sid <= 1470204) ||
                (sid >= 1520300 && sid <= 1520302) ||
                (sid >= 1540200 && sid <= 1540204) ||
                (sid >= 1581010 && sid <= 1581014) ||
                (sid >= 1590200 && sid <= 1590204) ||
                (sid >= 1601020 && sid <= 1601022) ||
                (sid >= 1630300 && sid <= 1630302) ||
                (sid >= 1631100 && sid <= 1631104) ||
                (sid >= 1680100 && sid <= 1680104))
            {
                AlignHeaderDamageTypeFromFirstHurt(data);
            }
        }

        private static void SetAllHurtDamageType(MobaSkillData data, byte newDmgType)
        {
            for (int p = 0; p < data.skillPhase.Count; p++)
            {
                List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                if (effs == null) continue;
                for (int e = 0; e < effs.Count; e++)
                {
                    MobaSkillData.SkillEffect ef = effs[e];
                    if ((int)ef.effectType == SKILL_EFFECT_SET_HURT)
                    {
                        ef.bDmgType = newDmgType;
                        effs[e] = ef;
                    }
                }
            }
        }

        private static void DisableUnintendedPhysicalSkillCrit(MobaSkillData data)
        {
            for (int p = 0; p < data.skillPhase.Count; p++)
            {
                List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                if (effs == null) continue;
                for (int e = 0; e < effs.Count; e++)
                {
                    MobaSkillData.SkillEffect ef = effs[e];
                    if ((int)ef.effectType == SKILL_EFFECT_SET_HURT && ef.bDmgType == 0 && ef.iCriCoe == 0)
                    {
                        ef.iCriCoe = 1;
                        effs[e] = ef;
                    }
                }
            }
        }

        private static void AlignHeaderDamageTypeFromFirstHurt(MobaSkillData data)
        {
            for (int p = 0; p < data.skillPhase.Count; p++)
            {
                List<MobaSkillData.SkillEffect> effs = data.skillPhase[p].skillEffects;
                if (effs == null) continue;
                for (int e = 0; e < effs.Count; e++)
                {
                    MobaSkillData.SkillEffect ef = effs[e];
                    if ((int)ef.effectType == SKILL_EFFECT_SET_HURT)
                    {
                        if (ef.bDmgType == 0)
                        {
                            data.damageType = MobaSkillData.DamageType.Phy;
                        }
                        else if (ef.bDmgType == 1)
                        {
                            data.damageType = MobaSkillData.DamageType.Magic;
                        }
                        else if (ef.bDmgType == 2)
                        {
                            data.damageType = MobaSkillData.DamageType.Real;
                        }
                        return;
                    }
                }
            }
        }
    }
}
