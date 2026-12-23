# 全英雄技能与机制全面巡检报告（第 4/4 批）

- **巡检基准**：`game-adventure-v55-merged-a16.apk`（`Tdr.bytes` 190 张 TDR 表、`skillflow.bytes` 2,108 份 XML、`Assembly-CSharp.dll` / `Assembly-CSharp-firstpass.dll`）与 `wemoba-lan/client-patch/`（纯只读核查）
- **总可玩英雄数（`HeroDesc.bHeroState == 0`，按 `wID` 升序）**：`N = 73`
- **本批次负责切片（4/4）**：`start = floor(3 * 73 / 4) = 54`，`end = floor(4 * 73 / 4) = 73`，共 **19 名英雄**
  - `(81, 电磁机皇)`、`(82, 永夜灯神)`、`(83, 恶魔之吻)`、`(84, 圣殿骑士)`、`(85, 虎威将军)`、`(86, 核金弹头)`、`(87, 猩红之影)`、`(88, 天猿首领)`、`(89, 兽灵守护)`、`(90, 吞神童子)`、`(91, 野性之力)`、`(92, 巨蟹座星皇)`、`(93, 次元突破)`、`(94, 瘟疫术士)`、`(95, 霜狼酋长)`、`(96, 神隐之界)`、`(97, 刀锋少女)`、`(98, 小丑傀儡师)`、`(102, 机械哥布林)`
- **巡检范围与性质**：8 大维度脚本全扫 + 第 2 轮字段/XML/源码交叉人工复核去伪；零正式代码修改，临时目录 `/tmp/gemini_hero_scan_b4` 已彻底清理。

---

## 一、批次总览表（19 名英雄）

| `wID` | 英雄名（英文代号） | 定位 (`bType`) | 有效皮肤（默认+额外） | 是否有问题 | 最高严重度 | 一句话结论 |
| :---: | :--- | :---: | :---: | :---: | :---: | :--- |
| `81` | 电磁机皇 (`dianchijihuang`) | 法师 (`3`) | `1081` + `1/5` | 否 | 正常 | 技能/Buff/XML 无 P0~P2 缺陷（`Buff 181040->181041` 为正常护盾攻速被动，已排除伪阳性）。 |
| `82` | 永夜灯神 (`amumu`) | 肉盾 (`1`) | `1082` + `0/5` | 否 | 正常 | 技能/Buff/XML/射程均正常。 |
| `83` | 恶魔之吻 (`nvqiang`) | 战士 (`2`) | `1083` + `1/5` | 否 | 正常 | 正常（大招 `弹幕风暴` `iCriCoe=0` 与文案“可触发暴击伤害”一致，已排除伪阳性）。 |
| `84` | 圣殿骑士 (`shengqishi`) | 辅助 (`4`) | `1084` + `0/5` | 否 | 正常 | 技能/Buff/XML/射程均正常。 |
| `85` | 虎威将军 (`zhaoyun`) | 战士 (`2`) | `1085` + `2/5` | 否 | 正常 | 技能/Buff/XML/射程均正常（大招 `SetDirTransform` 10.5m 属固定冲刺配置，需结合实战手感复核）。 |
| `86` | 核金弹头 (`aobama`) | 战士 (`2`) | `1086` + `1/5` | **是** | **P1** | 强化普攻取消前摇可连发多发；另有普攻 8.5m vs 2 技能 5.0m 射程倒挂（P3）。 |
| `87` | 猩红之影 (`jie`) | 战士 (`2`) | `1087` + `1/5` | 否 | 正常 | 技能/Buff/XML/射程均正常。 |
| `88` | 天猿首领 (`xingxing`) | 肉盾 (`1`) | `1088` + `1/5` | **是** | **P1** | 强化普攻取消前摇可连发多发；`SelfVarMgr` 4 个变量存在克隆/镜像共享风险（P2）。 |
| `89` | 兽灵守护 (`huniu`) | 战士 (`2`) | `1089` + `0/5` | 否 | 正常 | 技能/Buff/XML/射程均正常。 |
| `90` | 吞神童子 (`gelumen`) | 战士 (`2`) | `1090` + `0/5` | **是** | **P0** | 2 技能封魔无限连晕+未打断施法（P0）；1 技能锁死 5m、强化普攻连发、2 技能伤类撕裂（P1）；大招透明除零/背对目标/印记共享（P2）；射程倒挂（P3）。 |
| `91` | 野性之力 (`panshen`) | 肉盾 (`1`) | `1091` + `0/5` | **是** | **P1** | 2 技能 `烈风旋杀` 表头法术 vs 效果物理且 `iCriCoe=0` 可意外暴击；PVE 大招伤类表头撕裂（P2）。 |
| `92` | 巨蟹座星皇 (`magelite`) | 战士 (`2`) | `1092` + `0/5` | 否 | 正常 | 技能/Buff/XML/射程均正常。 |
| `93` | 次元突破 (`liubi`) | 法师 (`3`) | `1093` + `0/5` | **是** | **P2** | `Buff 193002` 使用 `SelfVarMgr` 变量 `"magecoe"`，克隆/镜像模式存在跨施法者共享风险（已排除误命中的 `h_anyingwuzhe_skilla03_fire`）。 |
| `94` | 瘟疫术士 (`qiongen`) | 法师 (`3`) | `1094` + `0/5` | 否 | 正常 | 技能/Buff/XML/射程均正常。 |
| `95` | 霜狼酋长 (`feiluozha`) | 战士 (`2`) | `1095` + `0/5` | **是** | **P2** | 大招 `绝望壁垒` (`1950300/1950301`) 表头法术 (`hdr=1`) vs 效果物理 (`bDmgType=0`, `iCriCoe=1`) 标签撕裂。 |
| `96` | 神隐之界 (`qige`) | 战士 (`2`) | `1096` + `0/5` | 否 | 正常 | 正常（`Buff 196000/196001` 为正常姿态切换强化普攻被动，已排除伪阳性）。 |
| `97` | 刀锋少女 (`yexiaoxiao`) | 战士 (`2`) | `1097` + `0/5` | **是** | **P2** | 2 技能 `地缚守护` 与大招 `天地共鸣` 表头法术 vs 效果物理；`daofengshaonv_skilla01_fire` 含未实现的 `rotToHit=True`。 |
| `98` | 小丑傀儡师 (`moli`) | 法师 (`3`) | `1098` + `0/5` | **是** | **P1** | 大招 `傀儡冲撞` 文案写“造成法术伤害”且用 `iMagicCoe=3500/3800` + 法术吸血，但 `eff[0].bDmgType=0`（实际按物理护甲结算！）。 |
| `102` | 机械哥布林 (`Dijingjiqiren`) | 战士 (`2`) | `1102` + `0/5` | **是** | **P1** | 强化普攻取消前摇可连发多发（`h_dijingjiqiren_attack02` `dmg=2333 < qy=4000`）。 |

---

## 二、P0 / P1 重点缺陷详情

### `[P0]` 吞神童子 (`wID = 90`, `gelumen`) — 2 技能 `印生花` 无限连晕且未打断触发当次敌方技能
- **定位**：`BuffDesc[190200]`（关联技能 `1900200..1900204`、`Buff 190201`）
- **实锤证据**：
  - `BuffDesc[190200]` 配置 `iBuffTime = 50000`（5.0s）、`chRemovecnt = 0`（无移除条件）、`astEffects[0] = {bType=12 (BET_ADD_BUFF), bTrigger=41 (BETT_SkillCastingBefore), iTriggerParam1=0, iIntParam1=190201}`。
  - `190201` 为 2.0s 眩晕（`bType=45`）。由于 `iTriggerParam1=0` 且无消耗移除，5 秒封魔期内敌方每次释放主动技能均会**无限重复触发 2 秒眩晕**；且 `MobaSkill::PlaySkill` 在 `TriggerSkillCasting` 后未复检眩晕态，导致**敌方触发眩晕的当次技能仍会照常放出并扣 CD/蓝**。
- **最小修复建议**：将 `BuffDesc[190200].astEffects[0].iTriggerParam1` 设为 `1`（或在触发 `190201` 后立即 `RemoveBuff(190200)`）；并在 `MobaSkill::PlaySkill` 的 `TriggerSkillCasting` 后增加眩晕/禁魔态复检守卫中止当次施法。

### `[P1]` 小丑傀儡师 (`wID = 98`, `moli`) — 大招 `傀儡冲撞` 伤害类型配置错误（法术加成按物理护甲结算）
- **定位**：`SkillDesc[1980300]`（PVE）、`SkillDesc[1980301..1980302]`（PVP）
- **实锤证据**：
  - 技能文案明确写明：`“选择敌人向其冲撞，对其单位周围区域造成法术伤害并将其击飞”`。
  - 表头 `bDamageType = 1`（法术），`stDefaultPhase.astEffect[0]` 为 `SET_HURT(bEffType=15)`，`iPhyCoe = 0`、`iMagicCoe = 3500`（PVE）/ `3800`（PVP）、`iMgcStealCoe = 5000`（法术吸血）、`iCriCoe = 1`（禁暴击），但 **`bDmgType = 0`（物理伤害）**。
- **实战影响**：法师定位的小丑傀儡师大招实际走敌方**物理护甲**减免而非魔抗，且面板/回放显示法术伤害，属性结算与出装（法穿）严重错位。
- **最小修复建议**：在内存态 `MobaSkillData` 初始化时，将 `1980300..1980302` 的 `skillPhase[0].skillEffects[0].bDmgType` 由 `0` 修正为 `1`（法术伤害）。

### `[P1]` 野性之力 (`wID = 91`, `panshen`) — 2 技能 `烈风旋杀` 伤害类型撕裂且允许意外暴击
- **定位**：`SkillDesc[1910200]`（PVE）、`SkillDesc[1910201..1910204]`（PVP）
- **实锤证据**：
  - 表头 `bDamageType = 1`（法术），但 `stDefaultPhase.astEffect[0]` 为 `SET_HURT(bEffType=15, bDmgType=0, iPhyCoe=1800/2000, iStealCoe=5000, iCriCoe=0)`。
  - 因 `iCriCoe = 0`（`DamageCalculator::CriRate` 仅在 `iCriCoe > 0` 时屏蔽暴击），这发旋转技能不仅结算为物理伤害，还会意外触发暴击（同批 PVE 大招 `1910300` 同样 `hdr=1` vs `eff[0].bDmgType=0`，但 `iCriCoe=1` 已禁暴击）。
- **最小修复建议**：统一 `bDamageType` 与 `bDmgType` 为 `0`（物理），并将 `1910200..1910204` 的 `iCriCoe` 改为 `1` 屏蔽技能意外暴击。

### `[P1]` 核金弹头 (`wID = 86`) / 天猿首领 (`wID = 88`) / 吞神童子 (`wID = 90`) / 机械哥布林 (`wID = 102`) — 强化普攻取消前摇连发多发漏洞
- **定位与实锤证据**（均属与吞神童子同源的 `EN_ATTR_NORMAL_VARIANT(59)` 强化普攻漏洞）：
  - `86` **核金弹头 (`aobama`)**：`Buff 186001` 依赖 `bTrigger=19 (BETT_QianYao_OVER)` 核销；`h_aobama_normal_attack02.bytes` Node 9 `<NormalAttack>` 配 `bDynamicQianyao="False"`，出伤点 `mWaitTimeDamage = 2000`（0.20s）早于前摇结束点 `mWaitTimeQianYao = 4000`（0.40s）。
  - `88` **天猿首领 (`xingxing`)**：`Buff 188032`（`iBuffTime=30000`, `EN_ATTR_NORMAL_VARIANT=59`）；`tianyuanshouling_attack02_fire.bytes` Node 9 `<NormalAttack>` 配 `bDynamicQianyao="False"`，`mWaitTimeDamage = 2500`（0.25s）< `mWaitTimeQianYao = 3333`（0.33s）。
  - `90` **吞神童子 (`gelumen`)**：`Buff 190101`；`gelumen_attack02_fire.bytes` Node 5/9/10 配 `bDynamicQianyao="False"`，`mWaitTimeDamage = 1300`（0.13s）< `mWaitTimeQianYao = 2500`（0.25s）。
  - `102` **机械哥布林 (`Dijingjiqiren`)**：`Buff 202201/202203` 依赖 `bTrigger=19` 核销；`h_dijingjiqiren_attack02.bytes` Node 5 `<NormalAttack>` 配 `bDynamicQianyao="False"`，`mWaitTimeDamage = 2333`（0.23s）< `mWaitTimeQianYao = 4000`（0.40s）。
- **实战影响**：在 `mWaitTimeDamage ~ mWaitTimeQianYao` 窗口内通过释放技能或受控打断取消前摇，`SNAttack::LogicEnterFinish` 因 `bDynamicQianyao == false` 不调用 `LogicEnterQiaoYao()`，导致弹道/伤害已出手但强化普攻 Buff 未消耗，可卡出连续多发强化普攻。
- **最小修复建议**：统一在 `SNAttack::LogicEnterDamage()` 发射出伤事件后，针对上述变体普攻（或全量 `EN_ATTR_NORMAL_VARIANT` 普攻）补调幂等的 `this.LogicEnterQiaoYao()`，既封堵连发漏洞又保留取消后摇连招手感。

### `[P1]` 吞神童子 (`wID = 90`, `gelumen`) — 1 技能锁死 5.0m + 2 技能伤害类型撕裂（补充汇总）
- 详见已有专题报告 `wemoba-lan/audits/audit-tunshen-skills.md`：
  - `gelumen_skilla01_fire.bytes` Node 32 `<SetDirTransform mSetTypeParam="0" mOffset="50000">` 无视 `SkillDesc[1900101..104].iDist`（4.5m -> 6.0m）成长；
  - `SkillDesc[1900200..204]` 表头 `bDamageType = 1`（法术）与 `astEffect[2]` `bDmgType = 0`（物理 + `iCriCoe = 0` 可暴击）撕裂。

---

## 三、P2 / P3 重点问题与跨英雄共性结论

1. **P2 表头 `bDamageType` 与 `SET_HURT.bDmgType` 标签撕裂（已禁暴击，不影响数值但误导回放/统计）**：
   - `95` **霜狼酋长** `绝望壁垒` (`1950300/1950301`)：`hdr=1`（法术）vs `eff[0].bDmgType=0`（物理，`iPhyCoe=10500/9600`, `iCriCoe=1`）。
   - `97` **刀锋少女** `地缚守护` (`1970200/1970201`) & `天地共鸣` (`1970300/1970301`)：`hdr=1`（法术）vs `eff[0].bDmgType=0`（物理，`iPhyCoe=1900~3600`, `iCriCoe=1`）。
   - `91` **野性之力** PVE 大招 `守护天降` (`1910300`)：`hdr=1` vs `eff[0].bDmgType=0`（`iCriCoe=1`）。
2. **P2 SkillFlow 危险节点**：
   - `90` **吞神童子** `gelumen_skilla03_fire.bytes` Node 2 `<Transparent timeLen="0">` 除零 `-Infinity/NaN`；Node 9 `<GetPositionRoleToward rotToHit="True">` 瞬移至目标身后背对目标。
   - `97` **刀锋少女** `daofengshaonv_skilla01_fire.bytes` Node 7 / Node 10 配 `<GetPositionRoleToward deltaDist="20000" backOfHit="False" rotToHit="True">`，因底层未读取 `rotToHit`，落点在目标身前时朝向取决于位移向量而非严格面向目标。
3. **P2 克隆模式（`1914`）/ 镜像局 `SelfVarMgr` 跨施法者共享风险（确定性双端一致，零 Desync）**：
   - `88` **天猿首领**：`Buff 188052/188053/188055/188056` 读写 `sp1`、`selfvar1`、`iShoulinVar1`、`iShoulinVar2`。
   - `90` **吞神童子**：`Buff 190001/190300` 读写目标身上的 `"assassincoe"`（多人互抢/互相清零）。
   - `93` **次元突破**：`Buff 193002` 读写 `"magecoe"`。
4. **P3 人机 AI 射程倒挂**：
   - `86` **核金弹头**：PVP 普攻射程 `8.5m` vs 2 技能 `核动力冲刺` `5.0m`。
   - `90` **吞神童子**：PVP 普攻射程 `8.5m` vs 1 技能 Lv1~3 (`4.5~5.5m`) / 2 技能 `4.0m`。
5. **维度 7（皮肤与推荐出装）与维度 8（现有补丁兼容性）**：
   - 全部 19 名英雄的默认皮肤（`1081..1098, 1102`）均存在于 `HeroSkinDesc`；`astSkinList` 中的无表项占位 ID 已被现有 `WemobaLanDetRandom::IsValidSkinForHero`（校验 `GetSkinDesc != null`）安全拦截回退原皮。
   - `PVPShopRecommendDesc`（共 126 行）按职业大类 `bRecommendType ∈ {1, 2, 3, 4, 10}` 推荐，无单英雄缺表崩溃风险。
   - 只读核查 `wemoba-lan/client-patch/patcher/WemobaPatcher.cs` 与 `runtime/*.cs` 确认：**不存在任何针对 `wID = 81..98, 102` 的误伤或特判逻辑**（搜索命中的 `84` 为 `UIEntryFun = 84` 房间入口枚举，`96` 为 UI 宽度 `maxW = 96`）。

---

## 四、第 2 轮已剔除的伪阳性告警

- `81` **电磁机皇** `Buff 181040 -> 181041`：`181041` 为 5s 护盾+攻速增益（`bType=4, 6`），非硬控无限眩晕。
- `83` **恶魔之吻** `弹幕风暴` (`1830300/1830301`)：`iCriCoe=0` 允许暴击，与技能描述 `"并且可触发暴击伤害"` 完全一致，属刻意设计。
- `93` **次元突破** 误扫入 `h_anyingwuzhe_skilla03_fire`：经查 `SkillDesc[1931006]` 仅引用 `H_anyingwuzhe_skill_passive`，未引用暗影舞者大招 XML，该条属前缀匹配误报，已剔除。
- `96` **神隐之界** `Buff 196000/196001 -> 196002/196003`：为姿态切换强化普攻被动（`EN_ATTR_NORMAL_VARIANT(59)`），非硬控无限触发。
