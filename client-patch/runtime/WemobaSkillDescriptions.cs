using System;
using System.Collections.Generic;
using System.Text;
using MAMI_Logic;
using Moba.Skill;
using MobaResDBMeta;
using A = MobaResDBMeta.AttrType;
using F = WemobaLan.WemobaHeroAttrPanel;

namespace WemobaLan
{
    internal static class WemobaSkillDescriptions
    {
        const string Physical = "[FF7200]", Magic = "[96FF00]", End = "[-]";
        static readonly Dictionary<int, string> originals = new Dictionary<int, string>();
        static readonly Dictionary<int, string> nativeTips = new Dictionary<int, string>();
        static readonly Dictionary<DataKey1, SkillTipsDesc> officialTips = new Dictionary<DataKey1, SkillTipsDesc>();
        static Dictionary<int, string> serverTemplates = new Dictionary<int, string>();
        static readonly Dictionary<int, string> serverText = new Dictionary<int, string>();
        static readonly Dictionary<int, int[]> extra = new Dictionary<int, int[]>();
        static Dictionary<DataKey1, BuffDescCompress> buffs;
        static Dictionary<DataKey1, CreatureDescCompress> creatures;
        static Dictionary<DataKey1, SkillTipsDesc> tips;
        static Dictionary<DataKey1, MobaSkillData> skills;
        static readonly Dictionary<int, int[]> phaseIds = new Dictionary<int, int[]>();
        static Dictionary<DataKey1, MobaSkillData> workingSkills;
        internal static int Generation;

        // The native decoder drops the two optional attribute columns.
        internal static void Capture(SkillDesc row)
        {
            if (row == null) return;
            extra.Remove(row.iId);
            if (row.nPhasesCount > 0) phaseIds[row.iId] = row.phases;
            else phaseIds.Remove(row.iId);
            CapturePhase(row.iId, 0, row.stDefaultPhase);
        }

        static void CapturePhase(int id, int phase, SkillPhase raw)
        {
            if (raw == null) return;
            for (int i = 0; i < raw.astEffect.Length; ++i)
            {
                SkillEffectDesc e = raw.astEffect[i];
                if (e.iAttr1ID == 0 || e.iAttr1Coe == 0) continue;
                int[] pairs;
                if (!extra.TryGetValue(id, out pairs)) extra[id] = pairs = new int[66];
                int index = (phase * 3 + i) * 2;
                pairs[index] = e.iAttr1ID;
                pairs[index + 1] = e.iAttr1Coe;
            }
        }

        internal static void Register(MobaSkillData data)
        {
            originals[data.iSkillId] = data.description;
        }

        static void BindTips(GameDataMgr dm)
        {
            Dictionary<DataKey1, SkillTipsDesc> table = ((GameData<DataKey1, SkillTipsDesc>)
                dm.gameTables[typeof(SkillTipsDesc).GetHashCode()]).dataTable;
            if (tips == table) return;
            tips = table;
            officialTips.Clear();
            nativeTips.Clear();
            serverTemplates.Clear();
            foreach (KeyValuePair<DataKey1, SkillTipsDesc> pair in table)
                officialTips.Add(pair.Key, WemobaBalanceTables.CopyTip(pair.Value, true));
        }

        internal static void SetServerTips(GameDataMgr dm, Dictionary<int, string> templates)
        {
            BindTips(dm);
            serverTemplates = templates;
        }

        static void WriteTip(SkillTipsDesc tip, string text)
        {
            text = text.Replace("{", "（").Replace("}", "）");
            if (Encoding.UTF8.GetByteCount(text) >= 1020)
            {
                char[] chars = text.ToCharArray();
                int stop = 0, bytes = 0, safe = 0, depth = 0;
                while (stop < text.Length)
                {
                    int length = chars[stop] >= 0xd800 && chars[stop] <= 0xdbff && stop + 1 < chars.Length ? 2 : 1;
                    bytes += Encoding.UTF8.GetByteCount(chars, stop, length);
                    if (bytes > 1016) break;
                    if (text[stop] == '[')
                    {
                        if (stop + 2 < text.Length && text[stop + 1] == '-') --depth;
                        else if (stop + 7 < text.Length && text[stop + 7] == ']') ++depth;
                    }
                    stop += length;
                    if (depth == 0 && text[stop - 1] != '[' && text[stop - 1] != '-') safe = stop;
                }
                text = text.Substring(0, safe) + "…";
            }
            tip.szSkillTips = new byte[1024];
            GameDataMgr.StringToDBBytes(tip.szSkillTips, text);
        }

        static string Resolve(SkillTipsDesc tip, string text)
        {
            for (int i = 0; i < tip.iPhasesCount; ++i)
            {
                PhaseParam p = tip.astPhaseList[i];
                string value = GameDataMgr.GetDBString(p.szParam);
                for (int j = 0; j < p.astAdditionList.Length; ++j)
                {
                    if (p.astAdditionList[j] == null) continue;
                    string add = GameDataMgr.GetDBString(p.astAdditionList[j].szAdditionType);
                    if (add != "0") value += add;
                }
                text = text.Replace("{" + i + "}", value);
            }
            return text.Replace("/n", "\n");
        }

        internal static void RebuildAll(GameDataMgr dm)
        {
            object s, b, t;
            if (dm == null || !dm.gameTables.TryGetValue(typeof(MobaSkillData).GetHashCode(), out s) ||
                !dm.gameTables.TryGetValue(typeof(BuffDescCompress).GetHashCode(), out b) ||
                !dm.gameTables.TryGetValue(typeof(SkillTipsDesc).GetHashCode(), out t)) return;
            skills = ((GameData<DataKey1, MobaSkillData>)s).dataTable;
            creatures = ((GameData<DataKey1, CreatureDescCompress>)
                dm.gameTables[typeof(CreatureDescCompress).GetHashCode()]).dataTable;
            buffs = ((GameData<DataKey1, BuffDescCompress>)b).dataTable;
            BindTips(dm);
            bool ranked = WemobaLanSession.IsOfficialRankedMatch();
            ++Generation;
            serverText.Clear();
            foreach (MobaSkillData data in skills.Values)
            {
                string description;
                if (!originals.TryGetValue(data.iSkillId, out description)) Register(data);
                else if (ranked) data.description = description;
            }
            // Replace live rows from the detached TDR snapshot on every mode change.
            // Only working copies lose their phase parameters during formatting.
            foreach (KeyValuePair<DataKey1, SkillTipsDesc> pair in officialTips)
            {
                SkillTipsDesc original = pair.Value;
                tips[pair.Key] = WemobaBalanceTables.CopyTip(original, ranked);
                if (ranked) continue;
                int id = original.iSkillID;
                string template;
                if (serverTemplates.TryGetValue(id, out template)) serverText[id] = Resolve(original, template);
                if (!nativeTips.ContainsKey(id))
                    nativeTips[id] = Resolve(original, GameDataMgr.GetDBString(original.szSkillTips));
            }
            if (ranked) return;
            if (workingSkills != skills)
            {
                // Rows with balance edits already swap with detached originals.
                // Description-only edits also need their own row, but never edit phases.
                List<DataKey1> keys = new List<DataKey1>(skills.Keys);
                for (int i = 0; i < keys.Count; ++i)
                {
                    DataKey1 key = keys[i];
                    MobaSkillData data = skills[key];
                    if (officialTips.ContainsKey(key) || IsHeroSkill(data.iSkillId))
                        skills[key] = WemobaBalanceTables.CopySkill(data);
                }
                workingSkills = skills;
            }
            Dictionary<DataKey1, SkillPhase> phases = ((GameData<DataKey1, SkillPhase>)
                dm.gameTables[typeof(SkillPhase).GetHashCode()]).dataTable;
            foreach (KeyValuePair<int, int[]> entry in phaseIds)
            {
                int phase = 0;
                for (int i = 0; i < entry.Value.Length; ++i)
                {
                    SkillPhase raw;
                    int key = entry.Value[i];
                    if (key != 0 && phases.TryGetValue(DataKey1.Key(key), out raw))
                        CapturePhase(entry.Key, ++phase, raw);
                }
            }
            phaseIds.Clear();
            foreach (SkillTipsDesc tip in tips.Values)
            {
                int id = tip.iSkillID;
                MobaSkillData data;
                if (!skills.TryGetValue(DataKey1.Key(id), out data))
                {
                    // Some passives only have a SkillTips row.
                    WriteTip(tip, HasServerTip(id) ? serverText[id] : nativeTips[id]);
                    continue;
                }
                data.description = Render(data, null);
                // The native comparison panel only accepts whole seconds.
                // Fractional cooldowns stay in the exact description.
                tip.iCoolDown = data.iCoolDown % 10000 == 0 ? data.iCoolDown / 10000 : 0;
                tip.iConsume = data.iConsume;
                tip.iCastDist = data.iDist / 100;
            }
            foreach (SkillTipsDesc tip in tips.Values)
            {
                MobaSkillData data;
                if (!skills.TryGetValue(DataKey1.Key(tip.iSkillID), out data)) continue;
                WriteTip(tip, LevelText(data, tip.iMaxLevel));
            }
            foreach (MobaSkillData data in skills.Values)
            {
                int id = data.iSkillId;
                if (IsHeroSkill(id) && !nativeTips.ContainsKey(id))
                    data.description = Render(data, null);
            }
        }

        // PVPSkillCtrl and SkillTipPVPInfo both open the first rank. Merge only
        // identical sentence structures, leaving each runtime skill at its own rank.
        static string LevelText(MobaSkillData data, int count)
        {
            if (count <= 1 || data.iSkillId % 10 != 1) return data.description;
            string[] levels = new string[count];
            int[] positions = new int[count];
            levels[0] = data.description;
            for (int i = 1; i < count; ++i)
            {
                MobaSkillData other;
                if (!skills.TryGetValue(DataKey1.Key(data.iSkillId + i), out other)) return data.description;
                levels[i] = other.description;
            }
            StringBuilder result = new StringBuilder();
            while (positions[0] < levels[0].Length)
            {
                char c = levels[0][positions[0]];
                bool numeric = c >= '0' && c <= '9';
                string first = null;
                bool different = false;
                int start = result.Length;
                for (int i = 0; i < count; ++i)
                {
                    int pos = positions[i];
                    string text = levels[i];
                    if (pos == text.Length) return data.description;
                    if (!numeric)
                    {
                        if (text[pos] != c) return data.description;
                        ++positions[i];
                        continue;
                    }
                    while (positions[i] < text.Length)
                    {
                        char digit = text[positions[i]];
                        if ((digit < '0' || digit > '9') && digit != '.') break;
                        ++positions[i];
                    }
                    if (pos == positions[i]) return data.description;
                    string number = text.Substring(pos, positions[i] - pos);
                    if (i == 0) first = number;
                    else { result.Append('/'); different |= number != first; }
                    result.Append(number);
                }
                if (!numeric) result.Append(c);
                else if (!different) result.Length = start + first.Length;
            }
            for (int i = 1; i < count; ++i)
                if (positions[i] != levels[i].Length) return data.description;
            return result.ToString();
        }

        static bool IsHeroSkill(int id)
        {
            int slot = id % 10000;
            return Reworked(id) || id == 9000006 || (id >= 1671100 && id <= 1671104) || (id >= 1000000 && id < 2000000 &&
                ((slot >= 101 && slot <= 104) || (slot >= 201 && slot <= 204) ||
                 slot == 301 || slot == 302 || slot == 2001));
        }

        static string Seconds(int buffId)
        {
            return F.D4(buffs[DataKey1.Key(buffId)].iBuffTime) + "秒";
        }

        static bool HasServerTip(int id)
        {
            return serverText.ContainsKey(id);
        }

        static bool Reworked(int id)
        {
            int group = id / 10;
            return group == 127010 || group == 127020 || group == 127030 || group == 127200 ||
                group == 127300 || group == 138010 || group == 138020 || group == 138030 ||
                group == 190010 || group == 190020 || group == 190030 || group == 190200 ||
                group == 197010 || group == 197020 || group == 197030 || group == 197200;
        }

        static string Summary(int id)
        {
            if (HasServerTip(id) && !Reworked(id)) return serverText[id];
            string text;
            if (!originals.TryGetValue(id, out text) || string.IsNullOrEmpty(text)) nativeTips.TryGetValue(id, out text);
            switch (id / 10)
            {
                case 900000: return "解除可驱散的控制，获得" + Seconds(30000008) + "强霸体与控制免疫。";
                case 146030: return "轻点标记自身，拖至头像标记友方英雄。" + Seconds(146040 + id % 10) + "内死亡原地复活，恢复" +
                    (id == 1460302 ? "60%" : "40%") + "最大生命及100%法力，降低周围敌人50%移动速度和30%攻击速度，持续5秒。自身死亡时若大招未处于冷却且蓝量充足，自动消耗法力并进入冷却复活自身。";
                case 146200: return "提升附近友方部队攻速和移速。自身死亡时若大招未处于冷却且蓝量充足，自动消耗法力并进入冷却复活自身。";
                case 197010: return "突袭首个目标，再优先攻击其落点周围5米内的其他不同敌人。敌人不足时，剩余攻击回到首个目标。共4击，每击沉默敌人。0.75秒内返回首次落点，突袭期间无敌，返回后总移速提高30%，持续2秒。";
                case 197020: return "将周围5米内的敌人拉向自己，并获得护盾。";
                case 197030: return "对周围敌人连斩4段，自身无敌1.5秒。最后一击获得护盾，并将命中的敌人向外击退3米、眩晕0.75秒。野怪和建筑免疫击退。";
                case 197200: return "每命中4次触发拔刀斩，攻击前方" + F.D4(skills[DataKey1.Key(1972002)].iDist) +
                    "米扇形区域。每次出刀回复8%最大生命，并使三个主动技能的剩余冷却各缩短1秒。命中多人只触发一次。";
                case 154030: return "锁定目标，1.7秒后射出箭矢并晕眩目标。";
                case 190200: return WemobaHeroFixes.FlowerTip + "满层时显示四瓣花。";
                case 190010: return id == 1900105 ? "强化普攻，给目标添加1层印记。" :
                    "冲刺并隐身，" + Seconds(190101) + "内的下一次普攻获得强化，并给目标添加1层印记。";
                case 190020: return "造成伤害并添加1层印记，封印目标" + Seconds(190200) + "。目标首次施放技能时消耗封印，眩晕" +
                    Seconds(190201) + "，同时使其受到的物理和法术伤害提高30%，持续" + Seconds(190202) + "。";
                case 190030: return "冲向目标造成物理伤害。若目标有印记，消耗1层并立即重置往生花的冷却。";
                case 127010: return "向目标发射炸弹，命中时可触发皮奇的玩笑。";
                case 127020: return "使目标周围的敌人虚化3秒，无法普攻但可以施法，移动速度降低，受到的法术伤害增加。";
                case 127030: return "向目标投掷在敌人之间弹跳的伞弹，每次命中都可触发皮奇的玩笑。施放后3秒内总移速提高20%，被动立即就绪，冷却固定为0.3秒。";
                case 127200:
                case 127300: return "每8秒（受冷却缩减影响），皮奇的礼物或皮奇的奇迹下一次命中额外造成25 + 25%法术强度 + 50%攻击力的真实伤害，眩晕0.75秒并向外击退2米。野怪和建筑免疫击退。";
                case 138020: return "向10.45米内的目标突进，伤害周围敌人并提升自身攻速。";
                case 138010:
                    if (!buffs.ContainsKey(DataKey1.Key(WemobaDataOverlay.MonkeySpeedBuff))) return text;
                    return "立即隐身，留下假身承接敌方锁定、追踪弹道和可转移的负面印记，持续" + Seconds(138015 + id % 10) + "，假身承伤减半（50%）。移速变为（基础移速+额外移速）×150%，上限522，持续" + Seconds(WemobaDataOverlay.MonkeySpeedBuff) + "。闪现不破隐。到期、假身空血爆炸、主动普攻或施放筋斗云、棍影千叠时破隐。被动·救命毫毛：生命低于25%时自动施放，不耗蓝且独立冷却45秒（受冷却缩减影响）。";
                case 138030: return text + "。分身强化使金箍棒变大期间，范围增加15%至5.75米。救命毫毛触发时中断旋转，按未完成的时长比例返还当前大招冷却。";
                case 123020: return "召唤分身，优先攻击刃闪的目标。";
                case 141030: return "立即中断二技能旋转，斩杀目标。";
                case 139020:
                case 139030: return text + "。使现有分身剩余时间至少为6秒。";
                case 172030: return "持续治疗自身并提升移速。";
                case 167010: return "投出方天画戟。再次施放可冲向" + F.D4(skills[DataKey1.Key(id + 1000)].iDist) +
                    "米内的画戟，击飞沿途敌人并降低其护甲。";
                case 167110: return "冲向方天画戟，击飞沿途敌人并降低其护甲。";
                case 167020: return "被动提升攻速。主动使攻速加成翻倍，获得护盾并减速周围敌人。";
                case 167030: return "跃向敌方英雄，在目标脚下形成持续3.5秒的环形障碍。目标被击飞时，障碍仍在地面生成。再次施放可撤销障碍。";
                case 185010: return "接下来三次普攻加速。第三击造成额外伤害并击飞敌人，回复自身生命并缩短其他技能冷却。";
                case 185020: return "施放时获得0.5秒强霸体。冲向目标并减速周围敌人，提升自身攻击力。";
                case 185030: return "横扫周围" + F.D4(skills[DataKey1.Key(id)].iDist) +
                    "米内的敌人并击飞，提升自身护甲和魔抗。命中后可立即移动、普攻或施法。";
            }
            return text;
        }

        static string Name(A a)
        {
            switch (a)
            {
                case A.EN_ATTR_ATK: return "物理加成";
                case A.EN_ATTR_MAGIC: return "法术加成";
                case A.EN_ATTR_MAX_HP: return "最大生命";
                case A.EN_ATTR_HP: return "当前生命";
                case A.EN_ATTR_MAX_MP: return "最大法力";
                case A.EN_ATTR_ARMOR: return "护甲";
                case A.EN_ATTR_MAGIC_DEF: return "法抗";
                case A.EN_ATTR_MOVE_SPEED: return "移速";
                case A.EN_ATTR_SKILL_EFFECT: return "技能效果";
            }
            return null;
        }

        static string Color(A a, string value)
        {
            if (a == A.EN_ATTR_ATK) return Physical + value + End;
            if (a == A.EN_ATTR_MAGIC) return Magic + value + End;
            return value;
        }

        static long Product(int attr, int coe) { return (long)attr * coe / 10000L; }

        static void AddTerm(A a, int coe, ActorInfo actor, ref string formula, ref string live, ref long total)
        {
            if (coe == 0) return;
            if (formula.Length > 0) formula += " + ";
            formula += Color(a, F.Percent(coe) + Name(a));
            if (actor == null) return;
            long amount = Product(actor.attrib.GetAttr(a), coe);
            total += amount;
            if (live.Length > 0) live += "+";
            live += Color(a, amount.ToString());
        }

        static string Sum(int basis, string formula, string live)
        {
            if (formula.Length == 0) return basis.ToString();
            return (basis == 0 ? "" : basis + " + ") + "（" + formula + (live.Length == 0 ? "" : " = " + live) + "）";
        }

        internal static readonly A[] variables = { A.EN_ATTR_MAX_HP, A.EN_ATTR_HP, A.EN_ATTR_ATK, A.EN_ATTR_MAGIC_DEF,
            A.EN_ATTR_MAGIC, A.EN_ATTR_ARMOR, A.EN_ATTR_MOVE_SPEED, A.EN_ATTR_MAX_MP, A.EN_ATTR_SKILL_EFFECT };

        // Parse the linear terms only. Never evaluate combat RPN, assignments or target state.
        static string Linear(string raw, ActorInfo actor, out long total)
        {
            int basis = 0;
            total = 0;
            string formula = "", live = "", target = "";
            string[] terms = raw.Replace("(tar.en_attr_max_hp-tar.en_attr_hp)", "missing")
                .Replace("tar.en_attr_max_hp-tar.en_attr_hp", "missing").Split('+');
            for (int i = 0; i < terms.Length; ++i)
            {
                string term = terms[i];
                int number;
                if (int.TryParse(term, out number)) { basis += number; continue; }
                if (term.EndsWith("*att.level") && int.TryParse(term.Split('*')[0], out number))
                {
                    if (formula.Length > 0) formula += " + ";
                    formula += number + "×英雄等级";
                    if (actor != null)
                    {
                        long amount = (long)number * actor.RoleData.Level;
                        total += amount;
                        if (live.Length > 0) live += "+";
                        live += amount;
                    }
                    continue;
                }
                string[] parts = term.Split('*', '/');
                int top = 1, bottom = 1;
                if (term.IndexOf('*') >= 0 && !int.TryParse(parts[1], out top)) return null;
                if (term.IndexOf('/') >= 0 && (!int.TryParse(parts[parts.Length - 1], out bottom) || bottom <= 0)) return null;
                int coe = (int)(top * 10000L / bottom);
                if (parts[0] == "missing") { target += " + 目标已损生命" + F.Percent(coe); continue; }
                int j = 0;
                for (; j < variables.Length; ++j)
                {
                    A a = variables[j];
                    string key = a.ToString().ToLowerInvariant();
                    if (parts[0] == "att." + key) AddTerm(a, coe, actor, ref formula, ref live, ref total);
                    else if (parts[0] == "tar." + key) target += " + 目标" + Color(a, F.Percent(coe) + Name(a));
                    else continue;
                    break;
                }
                if (j == variables.Length) return null;
            }
            total += basis;
            string result = Sum(basis, formula, live);
            if (target.Length != 0)
            {
                total = -1;
                return result == "0" ? target.Substring(3) : result + target;
            }
            return result;
        }

        static string Formula(string expression, ActorInfo actor)
        {
            string raw = expression.ToLowerInvariant().Replace(" ", "");
            string note = "";
            if (raw.StartsWith("if("))
            {
                int left = raw.IndexOf('{'), right = raw.IndexOf(';');
                if (left < 0 || right <= left) return null;
                if (raw.StartsWith("if(skill.hitnum")) note = "，每多命中一人降低10%，最低30%";
                else if (raw.StartsWith("if(tar.ispassivemonster"))
                {
                    int cap = raw.IndexOf("){", right + 1);
                    int end = raw.IndexOf(';', cap + 2);
                    if (cap < 0 || end < 0) return null;
                    note = "，野怪上限" + raw.Substring(cap + 2, end - cap - 2);
                }
                else if (raw.StartsWith("if(tar.en_attr_hp<"))
                {
                    left = raw.LastIndexOf('{');
                    right = raw.LastIndexOf(';');
                    note = "，目标生命低于50%时翻倍，低于25%时三倍";
                }
                else if (raw.StartsWith("if(tar.shushicoe1"))
                {
                    left = raw.LastIndexOf('{');
                    right = raw.LastIndexOf(';');
                    note = "，另计传染与中毒伤害";
                }
                else return null;
                raw = raw.Substring(left + 1, right - left - 1);
            }
            raw = raw.Replace("*100/(tar.en_attr_armor+100)", "").Replace("*100/(tar.en_attr_magic_def+100)", "");
            if (raw.EndsWith("*(10-skill.hitnum)/10")) note = "，每多命中一人降低10%";
            if (raw.EndsWith("*(10+tar.jhtscoe*2)/10")) note = "，每层割裂提高20%";
            raw = raw.Replace("*(10-skill.hitnum)/10", "").Replace("*(10+tar.jhtscoe*2)/10", "").Replace(")*3/10", ")");
            if (raw.StartsWith("(") && raw.EndsWith(")")) raw = raw.Substring(1, raw.Length - 2);
            if (raw.IndexOf("+att.selfvar1") >= 0) { raw = raw.Replace("+att.selfvar1", ""); note = "，另计拨弦加成"; }
            int stack = raw.IndexOf("+(");
            if (stack > 0 && raw.EndsWith("*(att.selfvar1-1)"))
            {
                note = "，每层额外" + Formula(raw.Substring(stack + 2, raw.IndexOf(')', stack) - stack - 2), actor);
                raw = raw.Substring(0, stack);
            }
            long total;
            string result = Linear(raw, actor, out total);
            if (result == null) return null;
            return result + (actor != null && total >= 0 && raw.IndexOf("att.") >= 0 ? "（约" + total + "）" : "") + note;
        }

        static string Damage(MobaSkillData.SkillEffect e, ActorInfo actor, int id, int index)
        {
            string kind = e.bDmgType == 0 ? "物理伤害" : e.bDmgType == 1 ? "法术伤害" : "真实伤害";
            string note = "";
            if (!string.IsNullOrEmpty(e.szFormula))
            {
                if (e.szFormula.IndexOf("hit.dmg") < 0)
                {
                    string result = Formula(e.szFormula, actor);
                    return result == null ? null : "造成 " + result + kind;
                }
                if (e.szFormula.IndexOf("att.selfvar2") >= 0) note = "（危险温度提高50%）";
                if (e.szFormula.IndexOf("tar.objtype") >= 0) note = "（非建筑目标半血及以下提高20%）";
            }
            int basis = e.param[1], missing = e.param[2];
            long total = basis;
            string formula = "", live = "";
            AddTerm(A.EN_ATTR_ATK, e.iPhyCoe, actor, ref formula, ref live, ref total);
            AddTerm(A.EN_ATTR_MAGIC, e.iMagicCoe, actor, ref formula, ref live, ref total);
            int[] pairs;
            if (extra.TryGetValue(id, out pairs) && pairs[index] != 0)
                AddTerm((A)pairs[index], pairs[index + 1], actor, ref formula, ref live, ref total);
            if (basis == 0 && missing == 0 && formula.Length == 0) return null;
            string value = Sum(basis, formula, live);
            if (missing != 0) value += " + 目标已损生命" + F.Percent(missing);
            else if (live.Length != 0) note += (e.bDmgType == 2 ? "（约" : "（减伤前约") + total + "）";
            if (id / 10 == 197010) return "每击 " + value + kind + note;
            if (id / 10 == 197030)
                return "每段 " + value + kind + note + "，4段共" + basis * 4L + " + " + Color(A.EN_ATTR_ATK, F.Percent(e.iPhyCoe * 4L) + "物理加成");
            return "造成 " + value + kind + note;
        }

        static string Change(BuffEffectDescCompress e, ActorInfo actor)
        {
            A attr = (A)e.iIntParam1;
            bool rate = false;
            string name;
            switch (attr)
            {
                case A.EN_ATTR_MOVE_BASE_SPEED: name = "移速"; break;
                case A.EN_ATTR_MOVE_SPEED_RATE: name = "移速"; rate = true; break;
                case A.EN_ATTR_ATK_SPEED_RATE: name = "攻速"; rate = true; break;
                case A.EN_ATTR_ARMOR: name = "护甲"; break;
                case A.EN_ATTR_MAGIC_DEF: name = "法抗"; break;
                case A.EN_ATTR_ATK_GET_DMG_RATE:
                case A.EN_ATTR_AP_GET_DMG_RATE:
                    name = attr == A.EN_ATTR_ATK_GET_DMG_RATE ? "物理" : "法术";
                    name += "承伤（最终伤害）";
                    rate = true;
                    break;
                case A.EN_ATTR_PHY_REDUCTION: name = "物理减伤（计算双抗后）"; break;
                case A.EN_ATTR_MAG_REDUCTION: name = "法术减伤（计算双抗后）"; break;
                case A.EN_ATTR_IMMUNE_ALL_SKILL: return "技能免疫";
                case A.EN_ATTR_NO_NORMAL_ATTACKED: return "免疫普攻";
                case A.EN_ATTR_DISABLE_ALL_SKILL: return "沉默";
                case A.EN_ATTR_CAN_NOT_MOVE: return "定身";
                case A.EN_ATTR_HP: name = "生命"; break;
                case A.EN_ATTR_ATK: name = "攻击"; break;
                case A.EN_ATTR_MAGIC: name = "法术"; break;
                default: return null;
            }
            if (e.iIntParam2 != 0) return name + "设为" + e.iIntParam2;
            string result = "";
            for (int i = 0; i < 2; ++i)
            {
                string expr = e.GetString(i == 0 ? e.szStringParam1 : e.szStringParam2);
                if (string.IsNullOrEmpty(expr) || expr == "0") continue;
                int number;
                if (int.TryParse(expr, out number))
                    result += (number > 0 ? "+" : "") + (rate || i == 1 ? F.Percent(number) : number.ToString());
                else
                {
                    string value = Formula(expr, actor);
                    if (value != null) result += "变化" + value + (i == 1 ? "（万分比）" : "");
                }
            }
            return result.Length == 0 ? null : name + result;
        }

        static void Line(List<string> lines, string text)
        {
            if (!string.IsNullOrEmpty(text) && !lines.Contains(text)) lines.Add(text);
        }

        static void Buff(List<string> lines, int id, ActorInfo actor, List<int> visited)
        {
            if (id <= 0 || visited.Contains(-id)) return;
            visited.Add(-id);
            BuffDescCompress buff;
            if (!buffs.TryGetValue(DataKey1.Key(id), out buff)) return;
            string duration = buff.iBuffTime > 0 ? "，持续" + F.D4(buff.iBuffTime) + "秒" : "";
            for (int i = 0; i < buff.astEffects.Length; ++i)
            {
                BuffEffectDescCompress e = buff.astEffects[i];
                string value = null;
                switch ((BuffEffectType)e.bType)
                {
                    case BuffEffectType.BET_ADD_BUFF:
                        if (e.bTrigger == 0) Buff(lines, e.iIntParam1, actor, visited);
                        break;
                    case BuffEffectType.BET_FIELD_MAGIC:
                        MobaSkillData field;
                        if (skills.TryGetValue(DataKey1.Key(e.iIntParam1), out field))
                            Effects(lines, field, actor, visited);
                        else Buff(lines, e.iIntParam1, actor, visited);
                        break;
                    case BuffEffectType.BET_SKILL_PHASE_EFFECT:
                        MobaSkillData triggered;
                        if (skills.TryGetValue(DataKey1.Key(e.iIntParam2), out triggered))
                            Effects(lines, triggered, actor, visited);
                        break;
                    case BuffEffectType.BET_ATTR_CHANGE:
                    case BuffEffectType.BET_ATTR_CHANGE_ONCE:
                        if (id == 172031 || id == 172032)
                        {
                            string heal = e.GetString(e.szStringParam1).Replace("tar.", "att.");
                            string perTick = Formula(heal, actor);
                            if (perTick != null)
                            {
                                value = "每秒回复" + perTick;
                                if (buff.iBuffTime == 100000)
                                    value += "，累计" + (id == 172031 ? "55%" : "65%") + "最大生命";
                            }
                        }
                        else value = Change(e, actor);
                        break;
                    case BuffEffectType.BET_ABSORBSIVE_SHIELD:
                        string shield = Formula(e.GetString(e.szStringParam1), actor);
                        if (shield != null) value = "护盾 " + shield;
                        break;
                    case BuffEffectType.BET_FLAG:
                        switch ((ActorStateType)e.iIntParam1)
                        {
                            case ActorStateType.EPSI_NO_PHY_DAMAGE: value = "免疫物理伤害"; break;
                            case ActorStateType.EPSI_NO_MAGIC_DAMAGE: value = "免疫法术伤害"; break;
                            case ActorStateType.EPSI_CAN_NOT_BEDAMAGE: value = "免疫伤害"; break;
                            case ActorStateType.EPSI_CAN_NOT_COMM_ATTACK: value = "缴械"; break;
                            case ActorStateType.EPSI_NO_MOVE: value = "定身"; break;
                            case ActorStateType.EPSI_WUDI: value = "无敌"; break;
                            case ActorStateType.EPSI_ENDURE: value = "霸体"; break;
                        }
                        break;
                    case BuffEffectType.BET_DIZZY: value = "晕眩"; break;
                    case BuffEffectType.BET_SILENT: value = "沉默"; break;
                    case BuffEffectType.BET_TAUNT: value = "嘲讽"; break;
                    case BuffEffectType.BET_FEAR: value = "恐惧"; break;
                    case BuffEffectType.BET_BLIND: value = "致盲"; break;
                    case BuffEffectType.BET_IMPRISON: value = "禁锢"; break;
                    case BuffEffectType.BET_SUPRESS: value = "压制"; break;
                    case BuffEffectType.BET_KICKUP: value = "击飞"; break;
                    case BuffEffectType.BET_PULL: value = "拉扯"; break;
                    case BuffEffectType.BET_SLEEP: value = "睡眠"; break;
                    case BuffEffectType.BET_HIDE: value = "隐身"; break;
                    case BuffEffectType.BET_WUDI_EFFECT: value = "无敌"; break;
                    case BuffEffectType.BET_ENDURE_EFFECT: value = e.iIntParam1 == 1 ? "强霸体" : "霸体"; break;
                }
                if (!string.IsNullOrEmpty(value)) Line(lines, value + duration);
            }
        }

        // Positive IDs are skills and negative IDs are buffs. A field can
        // reapply its own source buff, so visit each row once per description.
        static void Effects(List<string> lines, MobaSkillData data, ActorInfo actor, List<int> visited)
        {
            int id = data.iSkillId;
            if (visited.Contains(id) || data.skillPhase == null) return;
            visited.Add(id);
            for (int p = 0; p < data.skillPhase.Count; ++p)
            {
                MobaSkillData.SkillPhase phase = data.skillPhase[p];
                if (phase.skillEffects == null) continue;
                for (int j = 0; j < phase.effectNum; ++j)
                {
                    MobaSkillData.SkillEffect e = phase.skillEffects[j];
                    if (e.effectType == SkillEffectType.SET_HURT)
                        Line(lines, Damage(e, actor, id, (p * 3 + j) * 2));
                    else if (e.effectType == SkillEffectType.SET_ADD_BUFF)
                        Buff(lines, e.param[0], actor, visited);
                    else if (e.effectType == SkillEffectType.SET_SKILL_FIELD)
                    {
                        CreatureDescCompress field;
                        if (creatures.TryGetValue(DataKey1.Key(e.param[0]), out field))
                        {
                            Buff(lines, field.iInitialBuffID, actor, visited);
                            Buff(lines, field.iInitialBuffID2, actor, visited);
                        }
                    }
                    else if (e.effectType == SkillEffectType.SET_CALL_SPLIT && id / 10 == 123020)
                        Line(lines, "分身继承" + F.Percent(e.param[3]) + "攻击，承受" + F.Percent(e.param[4]) + "伤害");
                    else if (e.effectType == SkillEffectType.SET_BEAT_UP) Line(lines, "击飞");
                }
            }
        }

        internal static string Render(MobaSkillData data, ActorInfo actor)
        {
            int id = data.iSkillId;
            if (WemobaLanSession.IsOfficialRankedMatch() || tips == null ||
                (!nativeTips.ContainsKey(id) && !IsHeroSkill(id))) return data.description;
            if (id / 10 == 127300) return Summary(id);
            List<string> lines = new List<string>();
            Line(lines, Summary(id));
            int summaryCount = lines.Count;
            if (id / 10 == 141030)
                Line(lines, "造成 " + (id == 1410302 ? "260 + 目标已损生命25%" : "150 + 目标已损生命18%") + "真实伤害");
            else if (id / 10 == 197200)
            {
                MobaSkillData.SkillEffect slash = skills[DataKey1.Key(1972002)].skillPhase[0].skillEffects[0];
                Line(lines, "造成 " + Formula("60+8*att.level+att.EN_ATTR_ATK*" + slash.iPhyCoe + "/10000", actor) + "物理伤害");
            }
            else if (id != 9000006 && id / 10 != 127200)
            {
                List<int> visited = new List<int>();
                if (id / 10 == 185010)
                    Line(lines, "前两击每次额外造成 " + Formula(WemobaHeroFixes.PlumStrikeBase(id % 10) +
                        "+att.EN_ATTR_ATK/10", actor) + "物理伤害，随普攻全额暴击");
                Effects(lines, data, actor, visited);
                if (id / 10 == 190010 && id != 1900105)
                {
                    Line(lines, "强化普攻");
                    Effects(lines, skills[DataKey1.Key(1900105)], actor, visited);
                }
                if (id / 10 == 197030) Buff(lines, id == 1970302 ? 197209 : 197208, actor, visited);
                if (id / 10 == 167010)
                {
                    Line(lines, "悍马冲撞");
                    Effects(lines, skills[DataKey1.Key(id + 1000)], actor, visited);
                }
                if (id / 10 == 138010)
                {
                    Line(lines, "假身爆炸");
                    Effects(lines, skills[DataKey1.Key(1381100 + id % 10)], actor, visited);
                    Line(lines, "强化普攻");
                    Effects(lines, skills[DataKey1.Key(1381000 + id % 10)], actor, visited);
                }
            }
            string original;
            if (!Reworked(id) && lines.Count == summaryCount && nativeTips.TryGetValue(id, out original) &&
                !HasServerTip(id) && id / 10 != 146030 && id / 10 != 146200 &&
                id / 10 != 139020 && id / 10 != 139030)
            {
                lines.Clear();
                Line(lines, original);
            }
            string costs = "";
            if (data.iCoolDown > 0) costs = "冷却 " + F.D4(data.iCoolDown) + "秒";
            if (data.iConsume > 0) costs += (data.consumeType == SkillConsumeType.SCT_ENERGE ? "  能量 " : "  蓝耗 ") + data.iConsume;
            if (data.iDist > 0) costs += (id / 10 == 138030 ? "  基础范围 " : id / 10 == 167010 ? "  投掷距离 " : "  距离 ") + F.D4(data.iDist) + "米";
            Line(lines, costs.Trim());
            return string.Join("\n", lines.ToArray());
        }
    }
}
