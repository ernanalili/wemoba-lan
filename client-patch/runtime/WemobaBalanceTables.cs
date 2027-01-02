using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using LitJson;
using Moba;
using Moba.Skill;
using MobaResDBMeta;

namespace WemobaLan
{
    internal static class WemobaBalanceTables
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly MethodInfo Copy = typeof(object).GetMethod("MemberwiseClone", Instance);
        private static readonly FieldInfo ArmCache = typeof(GameDataMgr).GetField("m_PVPArmDescTable", Instance);
        private static readonly MethodInfo Populate = typeof(GameDataMgr).GetMethod("PopulateArmTable", Instance);
        private static readonly FieldInfo Helper = typeof(WareDescCompress).GetField("helper", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly FieldInfo[] Stats = typeof(PVPArmDesc).GetFields(BindingFlags.Instance | BindingFlags.Public);
        private static readonly ArrayList snapshots = new ArrayList();
        private static readonly ArrayList staged = new ArrayList();
        private static GameDataMgr owner;

        // Keep the original row detached. Only deep working copies enter the live dictionaries.
        private static void Stage(IDictionary table, DataKey1 key, object row)
        {
            staged.Add(new object[] { table, key, row });
        }

        private static void Put(object[] change)
        {
            IDictionary table = (IDictionary)change[0];
            if (change[2] == null) table.Remove(change[1]);
            else table[change[1]] = change[2];
        }

        private static PVPArmBuff[] CopyPassives(PVPArmBuff[] source)
        {
            PVPArmBuff[] result = (PVPArmBuff[])CopyRecords(source);
            for (int i = 0; i < result.Length; ++i)
                if (result[i] != null) result[i].szDesc = (byte[])result[i].szDesc.Clone();
            return result;
        }

        private static Array CopyRecords(Array source)
        {
            Array result = (Array)source.Clone();
            for (int i = 0; i < source.Length; i++)
                if (source.GetValue(i) != null) result.SetValue(Copy.Invoke(source.GetValue(i), null), i);
            return result;
        }

        internal static SkillTipsDesc CopyTip(SkillTipsDesc source, bool includePhases)
        {
            SkillTipsDesc row = (SkillTipsDesc)Copy.Invoke(source, null);
            row.szSkillName = (byte[])source.szSkillName.Clone();
            row.szSkillTips = (byte[])source.szSkillTips.Clone();
            row.szCoolDownParam = (byte[])source.szCoolDownParam.Clone();
            row.szConsumeParam = (byte[])source.szConsumeParam.Clone();
            row.szCastDistParam = (byte[])source.szCastDistParam.Clone();
            if (!includePhases)
            {
                row.iPhasesCount = 0;
                row.astPhaseList = new PhaseParam[0];
                return row;
            }
            row.astPhaseList = (PhaseParam[])CopyRecords(source.astPhaseList);
            for (int i = 0; i < row.astPhaseList.Length; ++i)
            {
                PhaseParam phase = row.astPhaseList[i];
                if (phase == null) continue;
                phase.szPhaseName = (byte[])phase.szPhaseName.Clone();
                phase.szParam = (byte[])phase.szParam.Clone();
                phase.szDamageType = (byte[])phase.szDamageType.Clone();
                phase.astAdditionList = (PhaseAddtionParam[])CopyRecords(phase.astAdditionList);
                for (int j = 0; j < phase.astAdditionList.Length; ++j)
                {
                    PhaseAddtionParam add = phase.astAdditionList[j];
                    if (add != null) add.szAdditionType = (byte[])add.szAdditionType.Clone();
                }
            }
            return row;
        }

        internal static MobaSkillData CopySkill(MobaSkillData source)
        {
            return (MobaSkillData)Copy.Invoke(source, null);
        }

        private static void CopyPhases(MobaSkillData data)
        {
            data.skillPhase = new List<MobaSkillData.SkillPhase>(data.skillPhase);
            for (int i = 0; i < data.skillPhase.Count; i++)
            {
                MobaSkillData.SkillPhase p = data.skillPhase[i];
                p.rangeParam = (int[])p.rangeParam.Clone();
                p.skillEffects = new List<MobaSkillData.SkillEffect>(p.skillEffects);
                for (int j = 0; j < p.skillEffects.Count; j++)
                {
                    MobaSkillData.SkillEffect e = p.skillEffects[j];
                    e.param = (int[])e.param.Clone();
                    p.skillEffects[j] = e;
                }
                data.skillPhase[i] = p;
            }
        }

        // LoadPhaseFinishCheck runs before GameDataMgr publishes its skill dictionary.
        private static readonly List<MobaSkillData> pendingSkills = new List<MobaSkillData>();
        private static readonly ArrayList skillRows = new ArrayList();
        private static readonly ArrayList tdrRows = new ArrayList();
        private static IDictionary buffTable;
        private static bool official;

        internal static void EditSkill(MobaSkillData data)
        {
            pendingSkills.Add(CopySkill(data));
            CopyPhases(data);
        }

        internal static void SkillsReady(GameDataMgr dm)
        {
            IDictionary table = ((GameData<DataKey1, MobaSkillData>)dm.gameTables[typeof(MobaSkillData).GetHashCode()]).dataTable;
            skillRows.Clear();
            for (int i = 0; i < pendingSkills.Count; ++i)
            {
                MobaSkillData original = pendingSkills[i];
                skillRows.Add(new object[] { table, DataKey1.Key(original.iSkillId), original });
                // GameDataMgr copies iUseMode into a separate capability index.
                if (original.iSkillId == 1760204)
                {
                    HeroSkillCapability caps = ((GameData<DataKey1, HeroSkillCapability>)
                        dm.gameTables[typeof(HeroSkillCapability).GetHashCode()]).dataTable[DataKey1.Key(original.iRole)];
                    skillRows.Add(new object[] { caps.skillFlags, original.iSkillId, new SkillFlags(original.iUseMode, original.iFlag) });
                }
            }
            pendingSkills.Clear();
            if (official) Swap(skillRows);
            SyncMode();
        }

        internal static bool BeginTdr(IDictionary buffs)
        {
            if (buffTable == buffs) return false;
            buffTable = buffs;
            tdrRows.Clear();
            snapshots.Clear();
            return true;
        }

        internal static object EditRow(IDictionary table, int id)
        {
            DataKey1 key = DataKey1.Key(id);
            object row = table[key];
            tdrRows.Add(new object[] { table, key, row });
            if (row == null) return null; // newly inserted row, absent in ranked
            object work = Copy.Invoke(row, null);
            BuffDescCompress buff = work as BuffDescCompress;
            if (buff != null) buff.astEffects = (BuffEffectDescCompress[])CopyRecords(buff.astEffects);
            PVPArmDesc arm = work as PVPArmDesc;
            if (arm != null) arm.astBuffList = CopyPassives(arm.astBuffList);
            table[key] = work;
            return work;
        }

        // Preserve the native string pool on each effect and detach the new ID in ranked.
        internal static BuffDescCompress AddBuffCopy(Dictionary<DataKey1, BuffDescCompress> table, int source, int id, int duration)
        {
            if (EditRow(table, id) != null) throw new InvalidOperationException("Buff ID already in use: " + id);
            BuffDescCompress buff = (BuffDescCompress)Copy.Invoke(table[DataKey1.Key(source)], null);
            buff.iId = id;
            buff.iBuffTime = duration;
            buff.astEffects = (BuffEffectDescCompress[])CopyRecords(buff.astEffects);
            table[DataKey1.Key(id)] = buff;
            return buff;
        }

        private static void Swap(ArrayList rows)
        {
            for (int i = 0; i < rows.Count; ++i)
            {
                object[] item = (object[])rows[i];
                object live = ((IDictionary)item[0])[item[1]];
                Put(item);
                item[2] = live;
            }
        }

        internal static void FinishTdr()
        {
            // Align the new dictionary with the other tables before applying any mode transition.
            if (official) Swap(tdrRows);
            SyncMode();
        }

        internal static void SyncMode()
        {
            bool ranked = WemobaLanSession.IsOfficialRankedMatch();
            if (ranked == official) return;
            // A server patch may replace the very same row as a built-in edit.
            if (ranked) Swap(snapshots);
            Swap(skillRows);
            Swap(tdrRows);
            if (!ranked) Swap(snapshots);
            official = ranked;
            SkillHandlerMgr.Instance.Reset();
            // CreateSkill consults the per-driver pool before the static template index.
            BattleDriver driver = BattleDriver.Instance;
            if (driver != null && driver.skillFlowMgr != null && driver.skillFlowMgr.GetSkillFlowNum() == 0)
                driver.skillFlowMgr.Clean();
            SkillFlowMgr.ClearTemplate();
            WemobaDataOverlay.ClearSkillFlowCache();
            WemobaShopAndGems.ResetInBattlePreOrder();
            WemobaSkillTipUi.Reset();
            GameDataMgr dm = MAMI.CoreEntry.dataMgr;
            if (buffTable != null)
            {
                ArmCache.SetValue(dm, null);
                Populate.Invoke(dm, null);
            }
            WemobaSkillDescriptions.RebuildAll(dm);
        }

        private static int Count(JsonData row, string name)
        {
            return LanProtocol.HasKey(row, name) ? row[name].Count : 0;
        }

        private static void Skill(GameDataMgr dm, JsonData s, Dictionary<int, string> templates)
        {
            DataKey1 key = DataKey1.Key((int)s["iId"]);
            Dictionary<DataKey1, MobaSkillData> table =
                ((GameData<DataKey1, MobaSkillData>)dm.gameTables[typeof(MobaSkillData).GetHashCode()]).dataTable;
            MobaSkillData data = CopySkill(table[key]);
            if (LanProtocol.HasKey(s, "iCoolDown"))
            {
                data.iCoolDown = (int)s["iCoolDown"];
                data.fCoolDown = (int)s["iCoolDown"] / 10000f;
            }
            if (LanProtocol.HasKey(s, "iCoolDownExt")) data.mUnlimitedPvpCD = (int)s["iCoolDownExt"];
            if (LanProtocol.HasKey(s, "iConsume"))
            {
                data.iConsume = (int)s["iConsume"];
                data.fConsume = data.iConsume / 10f;
            }
            if (LanProtocol.HasKey(s, "iDist"))
            {
                data.iDist = (int)s["iDist"];
                data.fDist = data.iDist / 10000f;
            }
            CopyPhases(data);
            for (int i = 0; i < Count(s, "phases"); i++)
            {
                JsonData change = s["phases"][i];
                int index = (int)change["index"];
                MobaSkillData.SkillPhase phase = data.skillPhase[index];
                if (LanProtocol.HasKey(change, "iRange"))
                {
                    phase.iRange = (int)change["iRange"];
                    phase.fRange = phase.iRange / 10000f;
                }
                if (LanProtocol.HasKey(change, "iAttackPercent_D4")) phase.AttackPercent_D4 = (int)change["iAttackPercent_D4"];
                for (int j = 0; j < Count(change, "effects"); j++)
                {
                    JsonData v = change["effects"][j];
                    int pos = (int)v["index"];
                    MobaSkillData.SkillEffect e = phase.skillEffects[pos];
                    if (LanProtocol.HasKey(v, "iPhyCoe")) e.iPhyCoe = (int)v["iPhyCoe"];
                    if (LanProtocol.HasKey(v, "iMagicCoe")) e.iMagicCoe = (int)v["iMagicCoe"];
                    if (LanProtocol.HasKey(v, "iSkillCoe")) e.skillEffectCoe = (int)v["iSkillCoe"];
                    for (int k = 0; k < Count(v, "param"); k++) e.param[k] = (int)v["param"][k];
                    phase.skillEffects[pos] = e;
                }
                data.skillPhase[index] = phase;
            }
            Stage(table, key, data);
            if (LanProtocol.HasKey(s, "szSkillTips"))
                templates[data.iSkillId] = (string)s["szSkillTips"];
        }

        private static void Arm(GameDataMgr dm, JsonData a)
        {
            int id = (int)a["dwID"];
            DataKey1 key = DataKey1.Key(id);
            Dictionary<DataKey1, PVPArmDesc> table =
                ((GameData<DataKey1, PVPArmDesc>)dm.gameTables[typeof(PVPArmDesc).GetHashCode()]).dataTable;
            PVPArmDesc arm;
            bool create = !table.ContainsKey(key);
            bool icon = LanProtocol.HasKey(a, "szIcon");
            bool name = LanProtocol.HasKey(a, "szName");
            if (create || icon || name)
            {
                Dictionary<DataKey1, WareDescCompress> wares =
                    ((GameData<DataKey1, WareDescCompress>)dm.gameTables[typeof(WareDescCompress).GetHashCode()]).dataTable;
                WareDescCompress ware;
                if (create)
                {
                    if (!((id >= 9000 && id <= 9999) || (id >= 50000 && id <= 59999)) || wares.ContainsKey(key))
                        throw new InvalidOperationException("Invalid custom arm " + id);
                    // All 78 original PvP wares share this border, independent of iQuality.
                    ware = new WareDescCompress();
                    ware.dwID = (uint)id;
                    ware.bType = 4;
                    ware.bHeroType = 0;
                    ware.bColor = 2;
                    if (!icon) ware.szIcon = wares[DataKey1.Key((int)a["icon_template_arm_id"])].szIcon;
                }
                else ware = (WareDescCompress)Copy.Invoke(wares[key], null);
                DescCompressHelper helper = (DescCompressHelper)Helper.GetValue(null);
                if (icon) ware.szIcon = helper.GetStringId((string)a["szIcon"]);
                if (create || name) ware.szName = helper.GetStringId((string)a["szName"]);
                Stage(wares, key, ware);
            }
            if (create)
            {
                arm = new PVPArmDesc();
                arm.dwID = (uint)id;
                arm.bArmType = (byte)(int)a["bArmType"];
                arm.stSkillInfo = new PVPArmSkill();
            }
            else
            {
                arm = (PVPArmDesc)Copy.Invoke(table[key], null);
                arm.szDescription = (byte[])arm.szDescription.Clone();
                arm.ComposePartList = (ushort[])arm.ComposePartList.Clone();
                arm.astBuffList = CopyPassives(arm.astBuffList);
                arm.stSkillInfo = (PVPArmSkill)Copy.Invoke(arm.stSkillInfo, null);
            }
            if (name)
            {
                arm.szName = new byte[32];
                GameDataMgr.StringToDBBytes(arm.szName, (string)a["szName"]);
            }
            if (LanProtocol.HasKey(a, "dwSkillVirtualRoleID"))
            {
                arm.dwSkillVirtualRoleID = (uint)(int)a["dwSkillVirtualRoleID"];
                JsonData info = a["stSkillInfo"];
                arm.stSkillInfo.iID = (int)info["iID"];
                arm.stSkillInfo.iPriority = (int)info["iPriority"];
            }
            for (int i = 0; i < Stats.Length; i++)
            {
                FieldInfo f = Stats[i];
                if (f.FieldType == typeof(uint) && f.Name != "dwID" && f.Name != "dwSkillVirtualRoleID" && LanProtocol.HasKey(a, f.Name))
                    f.SetValue(arm, (uint)(int)a[f.Name]);
            }
            if (LanProtocol.HasKey(a, "iQuality")) arm.iQuality = (int)a["iQuality"];
            if (LanProtocol.HasKey(a, "szDescription"))
            {
                arm.szDescription = new byte[512];
                GameDataMgr.StringToDBBytes(arm.szDescription, (string)a["szDescription"]);
            }
            if (LanProtocol.HasKey(a, "ComposePartList"))
            {
                arm.ComposePartList = new ushort[3];
                arm.bComposePartNum = (byte)a["ComposePartList"].Count;
                for (int i = 0; i < arm.bComposePartNum; i++) arm.ComposePartList[i] = (ushort)(int)a["ComposePartList"][i];
            }
            if (LanProtocol.HasKey(a, "astBuffList"))
            {
                arm.bBuffNum = (byte)a["astBuffList"].Count;
                arm.astBuffList = new PVPArmBuff[3];
                for (int i = 0; i < 3; i++)
                {
                    PVPArmBuff buff = new PVPArmBuff();
                    arm.astBuffList[i] = buff;
                    if (i >= arm.bBuffNum) continue;
                    JsonData b = a["astBuffList"][i];
                    buff.iID = (int)b["iID"];
                    buff.iBuffID = (int)b["iBuffID"];
                    if ((buff.iBuffID == 13270003 || buff.iBuffID == 13470003) && buff.iID == 25) buff.iID = 125;
                    else if (buff.iBuffID == 14080002 && buff.iID == 32) buff.iID = 132;
                    else if (buff.iBuffID == 14090002 && buff.iID == 33) buff.iID = 133;
                    buff.iPriority = (int)b["iPriority"];
                    GameDataMgr.StringToDBBytes(buff.szDesc, (string)b["szDesc"]);
                }
            }
            Stage(table, key, arm);
        }

        private static void Shop(GameDataMgr dm, JsonData s)
        {
            Dictionary<DataKey2, PVPShopDesc> table =
                ((GameData<DataKey2, PVPShopDesc>)dm.gameTables[typeof(PVPShopDesc).GetHashCode()]).dataTable;
            PVPShopDesc shop = new PVPShopDesc();
            shop.iMapID = (int)s["iMapID"];
            shop.wCustomArmID = shop.wArmID = (ushort)(int)s["wArmID"];
            shop.bCustomListID_X = shop.bListID_X = (byte)(int)s["bListID_X"];
            shop.bCustomListID_Y = shop.bListID_Y = (byte)(int)s["bListID_Y"];
            DataKey2 key = new DataKey2();
            key.key1 = shop.iMapID;
            key.key2 = shop.wArmID;
            Stage(table, key, shop);
        }

        private static void Buff(GameDataMgr dm, JsonData b)
        {
            Dictionary<DataKey1, BuffDescCompress> table =
                ((GameData<DataKey1, BuffDescCompress>)dm.gameTables[typeof(BuffDescCompress).GetHashCode()]).dataTable;
            int id = (int)b["iId"];
            int src = LanProtocol.HasKey(b, "clone_from") ? (int)b["clone_from"] : id;
            BuffDescCompress buff = (BuffDescCompress)Copy.Invoke(table[DataKey1.Key(src)], null);
            buff.iId = id;
            buff.astEffects = (BuffEffectDescCompress[])CopyRecords(buff.astEffects);
            buff.astRemove = (BuffRemoveInfoCompress[])CopyRecords(buff.astRemove);
            if (LanProtocol.HasKey(b,"iBuffTime")) buff.iBuffTime = (int)b["iBuffTime"];
            if (LanProtocol.HasKey(b,"iTriggerIntParams1")) buff.iTriggerIntParams1 = (int)b["iTriggerIntParams1"];
            if (LanProtocol.HasKey(b,"iTriggerIntParams2")) buff.iTriggerIntParams2 = (int)b["iTriggerIntParams2"];
            if (LanProtocol.HasKey(b,"iTriggerIntParams3")) buff.iTriggerIntParams3 = (int)b["iTriggerIntParams3"];
            Stage(table, DataKey1.Key(id), buff);
        }

        internal static void Apply(GameDataMgr dm, JsonData patch)
        {
            if (official) throw new InvalidOperationException("Balance update in ranked mode");
            if (owner != dm) snapshots.Clear();
            owner = dm;
            ArrayList active = new ArrayList();
            for (int i = 0; i < snapshots.Count; i++)
            {
                object[] item = (object[])snapshots[i];
                active.Add(new object[] { item[0], item[1], ((IDictionary)item[0])[item[1]] });
                Put(item);
            }
            ArrayList previous = new ArrayList();
            bool prepared = false;
            try
            {
                Dictionary<int, string> templates = new Dictionary<int, string>();
                for (int i = 0; i < Count(patch,"skills"); i++) Skill(dm,patch["skills"][i],templates);
                for (int i = 0; i < Count(patch,"buffs"); i++) Buff(dm,patch["buffs"][i]);
                for (int i = 0; i < Count(patch,"arms"); i++) Arm(dm,patch["arms"][i]);
                for (int i = 0; i < Count(patch,"shops"); i++) Shop(dm,patch["shops"][i]);
                for (int i = 0; i < staged.Count; i++)
                {
                    object[] item = (object[])staged[i];
                    // Buff clones are staged before arms. Use their live values for
                    // custom hunting passives too, including 9001..9003.
                    PVPArmDesc arm = item[2] as PVPArmDesc;
                    if (arm != null) WemobaDataOverlay.DescribeHunting(arm, buffTable);
                    previous.Add(new object[] { item[0], item[1], ((IDictionary)item[0])[item[1]] });
                    Put(item);
                }
                ArmCache.SetValue(dm, null);
                Populate.Invoke(dm, null);
                snapshots.Clear();
                snapshots.AddRange(previous);
                WemobaSkillDescriptions.SetServerTips(dm, templates);
                prepared = true;
            }
            finally
            {
                staged.Clear();
                if (!prepared)
                {
                    for (int i = 0; i < previous.Count; i++) Put((object[])previous[i]);
                    for (int i = 0; i < active.Count; i++) Put((object[])active[i]);
                    ArmCache.SetValue(dm, null);
                    Populate.Invoke(dm, null);
                }
            }
        }
    }
}
