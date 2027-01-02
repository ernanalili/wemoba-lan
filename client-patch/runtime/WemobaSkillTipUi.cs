using System.Collections.Generic;
using MAMI;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaSkillTipUi
    {
        static SkillListCtrl list;
        static readonly List<PlaySkill> buttons = new List<PlaySkill>();
        static SkillTipInfo[] tips;
        static PlaySkill held;
        static MobaSkillData shown;
        static float nextScan, nextUpdate;
        static int generation;

        internal static void Reset()
        {
            list = null;
            buttons.Clear();
            tips = null;
            held = null;
            shown = null;
            nextScan = 0;
        }

        static void Collect(GameObject[] slots)
        {
            if (slots == null) return;
            for (int i = 0; i < slots.Length; ++i)
            {
                if (slots[i] == null) continue;
                Component[] items = slots[i].GetComponentsInChildren(typeof(PlaySkill), true);
                for (int j = 0; j < items.Length; ++j) buttons.Add((PlaySkill)items[j]);
            }
        }

        internal static void Tick()
        {
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            if (BattleUitls.CurrentBattle == null)
            {
                if (tips != null) Reset();
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (list == null || tips == null)
            {
                if (now < nextScan) return;
                nextScan = now + 0.5f;
                if (list == null) list = Object.FindObjectOfType(typeof(SkillListCtrl)) as SkillListCtrl;
                if (list == null) return;
                buttons.Clear();
                Collect(list.MiddleSkillContainer);
                Collect(list.downSlots);
                if (buttons.Count == 0) return;
                tips = new SkillTipInfo[buttons.Count];
            }
            for (int i = 0; i < buttons.Count; ++i)
            {
                PlaySkill button = buttons[i];
                if (button == null) { Reset(); return; }
                if (!button.isSkillTipShow || button.skillTip == null || !button.skillTip.activeInHierarchy) continue;
                SkillTipInfo tip = tips[i];
                if (tip == null || tip.gameObject != button.skillTip)
                    tip = tips[i] = (SkillTipInfo)button.skillTip.GetComponent(typeof(SkillTipInfo));
                if (tip == null || tip.decTxt1 == null || !tip.decTxt1.enabled || !tip.decTxt1.gameObject.activeInHierarchy) continue;
                if (held == button && shown != null && generation == WemobaSkillDescriptions.Generation && now < nextUpdate) return;
                BattleActor actor = BattleUitls.GetOwnerControlledActor();
                if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null || actor.actorInfo.RoleData == null || button.SkillParam == null) break;
                int cap = button.SkillParam.iCapIndex;
                MobaSkill skill = PlaySkill.GetHeroSkillByCapIndex(cap);
                MobaSkillData data = skill == null ? ActorDataBase.GetRoleSkill(actor.roleID, cap) : skill.skillData;
                if (data == null) break;
                held = button;
                shown = data;
                nextUpdate = now + 0.25f;
                generation = WemobaSkillDescriptions.Generation;
                string text = "[F4D7A5]" + WemobaSkillDescriptions.Render(data, actor.actorInfo) + "[-]";
                if (tip.decTxt1.text != text) tip.decTxt1.text = text;
                return;
            }
            held = null;
            shown = null;
        }
    }
}
