using System;
using MAMI;
using MAMI_Logic;
using Moba;
using MobaResDBMeta;
using UnityEngine;
using A = MobaResDBMeta.AttrType;

namespace WemobaLan
{
    internal static class WemobaHeroAttrPanel
    {
        static CombatInterface board;
        static GameObject page;
        static UIToggle detail;
        static Component[] first;
        static readonly UILabel[] columns = new UILabel[3];
        static float next;
        static bool opened;

        internal static void Reset()
        {
            board = null;
            page = null;
            detail = null;
            first = null;
            Array.Clear(columns, 0, columns.Length);
            opened = false;
            next = 0;
        }

        static void Changed()
        {
            if (detail == null || page == null) return;
            page.SetActive(detail.value);
            if (!detail.value) return;
            board.Against.SetActive(false);
            board.Hero.SetActive(false);
            next = 0;
        }

        static void Bind(GameObject panel)
        {
            board = (CombatInterface)panel.GetComponent(typeof(CombatInterface));
            Transform tabs = panel.transform.Find("chackbox");
            Transform one = tabs.Find("01"), two = tabs.Find("02");
            first = one.GetComponents(typeof(UIToggle));
            Transform third = tabs.Find("03");
            if (third == null)
            {
                third = NGUITools.AddChild(tabs.gameObject, two.gameObject).transform;
                third.name = "03";
                // Both prefabs use a vertical rail. Scale the hit boxes with the sprites.
                one.localScale = two.localScale = third.localScale = new Vector3(1, 0.65f, 1);
                one.localPosition = new Vector3(0, 93, 0);
                two.localPosition = new Vector3(0, 89, 0);
                third.localPosition = new Vector3(0, -85, 0);
                Component[] labels = third.gameObject.GetComponentsInChildren(typeof(UILabel), true);
                for (int i = 0; i < labels.Length; ++i)
                {
                    UILabel label = (UILabel)labels[i];
                    label.height = 220;
                    label.text = "个人详细属性";
                }
                page = NGUITools.AddChild(panel);
                page.name = "PersonalAttributes";
                page.SetActive(false);
                for (int i = 0; i < 3; ++i)
                {
                    UILabel label = (UILabel)NGUITools.AddChild(page).AddComponent(typeof(UILabel));
                    label.ambigiousFont = ((UILabel)labels[0]).ambigiousFont;
                    label.fontSize = 22;
                    label.depth = 10;
                    label.pivot = UIWidget.Pivot.TopLeft;
                    label.alignment = NGUIText.Alignment.Left;
                    label.width = 310;
                    label.height = 440;
                    label.spacingY = 12;
                    label.transform.localPosition = new Vector3(-466 + i * 318, 177, 0);
                    columns[i] = label;
                }
            }
            else
            {
                page = panel.transform.Find("PersonalAttributes").gameObject;
                for (int i = 0; i < 3; ++i)
                    columns[i] = (UILabel)page.transform.GetChild(i).GetComponent(typeof(UILabel));
            }
            Component[] toggles = third.GetComponents(typeof(UIToggle));
            for (int i = 0; i < toggles.Length; ++i)
            {
                UIToggle toggle = (UIToggle)toggles[i];
                toggle.onChange.Clear();
                toggle.startsActive = false;
                if (toggle.group != 2) continue;
                detail = toggle;
                toggle.activeSprite = null; // cloned reference points at Hero
                EventDelegate.Add(toggle.onChange, Changed);
            }
            opened = false;
        }

        internal static void Tick()
        {
            if (UIManager.Instance == null) return;
            GameObject panel = UIManager.Instance.GetInterface(BattleUitls.Is5v5Mode() ? "CombatInterface5v5" : "CombatInterface");
            if (panel == null || !panel.activeInHierarchy) { opened = false; return; }
            if (board == null || board.gameObject != panel) Bind(panel);
            if (!opened)
            {
                opened = true;
                for (int i = 0; i < first.Length; ++i) ((UIToggle)first[i]).value = true;
                board.OnAgainstPage(true);
                page.SetActive(false);
                return;
            }
            if (detail.value != page.activeSelf || (detail.value && (board.Against.activeSelf || board.Hero.activeSelf)))
                Changed();
            if (!detail.value || Time.realtimeSinceStartup < next) return;
            next = Time.realtimeSinceStartup + 0.25f;
            BattleActor actor = BattleUitls.GetOwnerControlledActor();
            if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null)
            {
                Set(0, "未控制英雄"); Set(1, ""); Set(2, "");
                return;
            }
            ActorInfo info = actor.actorInfo;
            ActorAttribute a = info.attrib;
            int speed = a.GetAttr(A.EN_ATTR_MOVE_SPEED), basis = a.GetAttrBase(A.EN_ATTR_MOVE_BASE_SPEED);
            int points = a.GetAttr(A.EN_ATTR_TENACITY), rate = a.GetAttr(A.EN_ATTR_TENACITY_RATE);
            string tough = Percent(rate);
            if (points > 0)
            {
                RoleLevelCoeDesc coe = info.RoleData == null ? null : ActorDataBase.GetRoleLevelCoeDesc((int)info.RoleData.Level);
                tough += "（" + points + "点）";
                if (coe != null && coe.iTenacity > 0)
                    tough += "\n同级参考  " + Percent(Math.Min(6000L, Math.Max(0L, rate + a.GetAttrBase(A.EN_ATTR_TENACITY) * 10000L / coe.iTenacity)));
            }
            Set(0, "[FFD582]当前属性[-]\n生命  " + a.GetAttr(A.EN_ATTR_HP) + " / " + a.GetAttr(A.EN_ATTR_MAX_HP)
                + "\n攻击  " + a.GetAttr(A.EN_ATTR_ATK) + "\n法术  " + a.GetAttr(A.EN_ATTR_MAGIC)
                + "\n护甲  " + a.GetAttr(A.EN_ATTR_ARMOR) + "\n法抗  " + a.GetAttr(A.EN_ATTR_MAGIC_DEF)
                + "\n韧性  " + tough + "\n基础移速  " + basis + "\n额外移速  " + (speed >= basis ? "+" : "") + (speed - basis)
                + "\n当前移速  " + speed);
            int crit = a.GetAttr(A.EN_ATTR_CRI);
            Set(1, "[FFD582]战斗属性[-]\n暴击率  " + Percent(a.GetAttr(A.EN_ATTR_CRI_RATE)) + (crit > 0 ? "（" + crit + "点，上限70%）" : "")
                + "\n暴击效果  " + Percent(20000 + a.GetAttr(A.EN_ATTR_CRI_DAM_RATE))
                + "\n固定物穿  " + a.GetAttr(A.EN_ATTR_ARMOR_PIERCE) + "\n百分比物穿  " + Percent(a.GetAttr(A.EN_ATTR_ARMOR_PIERCE_RATE))
                + "\n固定法穿  " + a.GetAttr(A.EN_ATTR_MD_PIERCE) + "\n百分比法穿  " + Percent(a.GetAttr(A.EN_ATTR_MD_PIERCE_RATE))
                + "\n冷却缩减  " + Percent(a.GetAttr(A.EN_ATTR_CD_REDUCTION)) + "\n攻击速度  " + D4(a.GetAttr(A.EN_ATTR_ATK_SPEED)) + "（D4）"
                + "\n回血 / 回蓝  " + a.GetAttr(A.EN_ATTR_HP_RECOVERY) + " / " + a.GetAttr(A.EN_ATTR_MP_RECOVER));
            HeroPVPAttrLevelDesc g = ActorDataBase.GetRoleAttrLevelDesc(info.iRole);
            Set(2, g == null ? "" : "[FFD582]每级成长[-]\n生命  " + D4(g.iHPLv) + "\n攻击  " + D4(g.iAttackLv)
                + "\n法术  " + D4(g.iAPLv) + "\n护甲  " + D4(g.iArmorLv) + "\n法抗  " + D4(g.iMagicDefLv)
                + "\n法力  " + D4(g.iMPLv) + "\n回血  " + D4(g.iHPRecoveryLv) + "\n回蓝  " + D4(g.iMPRecoveryLv)
                + "\n攻速  " + Percent(g.iAtkSpeedLv));
        }

        static void Set(int i, string value)
        {
            if (columns[i].text != value) columns[i].text = value;
        }

        internal static string D4(long value)
        {
            long n = Math.Abs(value);
            return (value < 0 ? "-" : "") + (n / 10000) + (n % 10000 == 0 ? "" : "." + (n % 10000).ToString("D4").TrimEnd('0'));
        }

        internal static string Percent(long value) { return D4(value * 100) + "%"; }
    }
}
