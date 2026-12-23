# 英雄「吞神童子（格鲁门 / `#90`）」全量技能机制、字节码与联机补丁三轮交叉深度核查报告

- **核查目标**：英雄「吞神童子」（`HeroDesc.wID = 90`，称号「格鲁门」，英文内部代号 `gelumen`，模型代号 `h_lanyancike`）
- **核查基准**：
  1. 底包程序集与资源：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk`（`Assembly-CSharp.dll`、`Assembly-CSharp-firstpass.dll`、`assets/Res/Tdr.bytes` 全量 190 张 TDR 二进制配置表、`assets/Res/skillflow.bytes` 全量 2,108 份 SkillFlow 节点图、APK 资源包清单）
  2. 客户端与联机补丁源码：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs`、`wemoba-lan/client-patch/runtime/{LanHooks.cs, WemobaLanDetRandom.cs, WemobaLanLockstepDriver.cs, WemobaLanSession.cs, WemobaLanNativeRoomUI.cs, LanProtocol.cs}`
- **核查性质**：100% 纯只读隔离调研与字节码实证（零正式代码修改、零 `build.sh` 执行、零服务端操作，临时解包目录 `/tmp/gemini_tunshen_audit` 已彻底清理）

---

## 一、核心结论总览（三轮核查汇总）

1. **机制真实定性（澄清角色名误导）**：
   尽管中文名为「吞神童子」，但经反序列化全量 190 张 TDR 表与 10 份 `gelumen_*.bytes` SkillFlow XML 证实，该英雄**不存在任何吞噬、吐出、腹中拘禁、变身或召唤物机制**（`SpellFieldDesc`、英雄级 `CreatureDescNew`、`SkinSkillReplaceDesc`、`SkinBuffReplaceDesc`、`SkillPhase` 扩展表均为 **0 条记录**）。其底层模型代号为 `h_lanyancike`（蓝眼刺客），实际技能组是一名**拥有 8.5m 超远射程飞行普攻的「三生花」印记突进爆发型物理战士/刺客**（被动叠印记 -> 1 技能冲刺隐身+强化普攻叠印记 -> 2 技能挂封魔检测眩晕+叠印记 -> 大招瞬移背刺消耗印记无限刷新冷却）。
2. **现有补丁交叉结论（`补丁引发` = 0 项）**：
   逐一核对 `WemobaPatcher.cs` 全部 13 大补丁模块、`runtime/*.cs` 帧同步/确定性随机/皮肤/宝石/AI 钩子及 `v55-merged` 18 个注入类，确认**现有补丁对吞神童子零误伤**；且补丁中的 `PlaySkill.dir.z` 纵向方向补传、`curAim` 锁敌前置同步、`RandomSelect` 确定性随机隔离、宝石 `bType = 2`（战士物理穿甲吸血套）与冷启动 `wID` 修复、占位皮肤 `10901..10905` 空表过滤回退均对吞神童子起到了**正向保护与修复作用**。
3. **缺陷与风险统计**：
   - **`原版缺陷` 共 9 项**（含 `P0` 机制级缺陷 1 项、`P1` 核心数值/技能行为缺陷 3 项、`P2` 表现/时序缺陷 4 项、`P3` 配置与 AI 射程倒挂瑕疵 1 项）。
   - **`联机潜在风险` 共 1 项**（`P2`：在 `1914` 克隆大作战或双端镜像对局中，受击目标身上的 `"assassincoe"` 印记变量未按施法者隔离，多名吞神童子会共享并互抢印记，但双端运算 100% 确定性一致，**不会引发帧同步 Desync**）。

### 全量核查分级矩阵

| 编号 | 分类 | 严重度 | 模块 / 技能 | 核心问题简述 | 关键定位（表字段 / XML / IL 偏移） |
| :--- | :---: | :---: | :--- | :--- | :--- |
| **BUG-ORIG-01** | **原版缺陷** | **P0** | 2技能 `印生花` (`Buff 190200`) | ① `chRemovecnt=0` 且 `iTriggerParam1=0`，5 秒内敌方每次放技能都会**无限重复触发 2 秒眩晕**（韧性减免或解控后放技能再次被晕）；② `TriggerSkillCasting` 在 `MobaSkill::PlaySkill @ IL_0087` 触发眩晕后未重检状态，**敌方触发眩晕的当次技能仍会照常放出并扣 CD/蓝** | `BuffDesc[190200]`、`BuffEffectOneShot::InitHandler @ IL_020F`、`OnMyCastingSkill @ IL_00D2`、`MobaSkill::PlaySkill @ IL_0087..IL_02B4` |
| **BUG-ORIG-02** | **原版缺陷** | **P1** | 1技能 `步生花` (`1900100..104`) | ① `SetDirTransform` 硬编码 `mSetTypeParam=0, mOffset=50000`，**全等级冲刺距离锁死 5.0m**，无视表配置 Lv1~4 `4.5m->6.0m` 成长（Lv1 超冲 0.5m，Lv3/Lv4/PVE 短冲 0.5~1.0m）；② 隐身与强化普攻 `HurtNode(8)` 挂在冲刺结束 `HeroTimeMove.output` 后，冲刺 0.125s 途中受控打断会空耗 10s CD 与蓝量却得不到隐身和强化普攻 | `gelumen_skilla01_fire.bytes` Node 32 / Node 8 / Node 22、`SetDirTransform::GetTargetPos @ IL_0094..IL_019E` |
| **BUG-ORIG-03** | **原版缺陷** | **P1** | 1技能强化普攻 `步生花变体` (`1900105` / `Buff 190101`) | `gelumen_Attack02_fire` 设 `bDynamicQianyao=False`，出伤点 `mWaitTimeDamage=1300`（0.13s）早于前摇结束点 `mWaitTimeQianYao=2500`（0.25s）；在 `0.133s~0.25s` 窗口内秒接 2/3 技能或受控打断，`SNAttack::LogicEnterFinish` 不调 `LogicEnterQiaoYao`，**首枚 150% AD+叠标弹道已飞出但 `Buff 190101` 不消耗，可单次 1 技能连续打出 2~3 发强化普攻** | `BuffDesc[190101]`、`gelumen_Attack02_fire.bytes` Node 5/9/10、`SNAttack::LogicEnterFinish @ IL_0000..IL_0011` |
| **BUG-ORIG-04** | **原版缺陷** | **P1** | 2技能 `印生花` (`1900200..204`) | 顶层 `SkillDesc.bDamageType=1`（法术，描述写“封魔法术”），但 `astEffect[2]` (`SET_HURT`) 漏填 `bDmgType=0`（物理）且 `iCriCoe=0`（允许暴击）、`iPhyCoe=4100`；实际按护甲结算**物理伤害、吃物理吸血且可随机打出 200%+ 暴击**，死亡回放 `OneDamage` 却记为法术伤害 | `SkillDesc[1900200..204]`、`DoHurtEffect::InitInput @ IL_00E4`、`DamageCalculator::CriRate @ IL_0006` |
| **BUG-ORIG-05** | **原版缺陷** | **P2** | 大招 `往生花` (`gelumen_skilla03_fire`) | 节点 2 `<Transparent>` 配了 `timeLen=0, startValue=1, endValue=0`，导致 `Transparent::OnStart` 除零算出 `deltaValue = -Infinity`，同帧渲染 `0f * -Infinity = NaN` 污染材质透明度；且第 1 个逻辑帧（0.066s）即提前移除共享 `track=1321`，在 `0.10s` 瞬移前提前显形闪烁 | `gelumen_skilla03_fire.bytes` Node 2 & Node 4、`Transparent::OnStart @ IL_007F..IL_009B`、`MtlEffEntry::UpdateTransparent @ IL_0022..IL_008A` |
| **BUG-ORIG-06** | **原版缺陷** | **P2** | 大招 `往生花` (`GetPositionRoleToward` + `TeleportNode`) | `GetPositionRoleToward` 完全未读取 XML 属性 `rotToHit='True'`，`TeleportNode(setRot=True)` 将施法者朝向设为 `(目标身后点 - 原位置)`，从正面瞬移到敌人身后 2m 时**人物背对敌人朝外空挥大招动画**，直至 `0.50s` `mFinishOut` 自动普攻才转回身 | `gelumen_skilla03_fire.bytes` Node 8 & 9、`GetPositionRoleToward::OnStart @ IL_002F..IL_00E1`、`TeleportNode::DoTeleport @ IL_001B..IL_0062` |
| **BUG-ORIG-07** | **原版缺陷** | **P2** | 大招被动 `往生花` (`Buff 190300`) | `MobaSkill::PlaySkill @ IL_03B3` 在起手 `t=0.00s` 即同步触发 `TriggerSkillCastFinished` 重置大招 CD 并扣减 `tar.assassincoe - 1`；若在 `0.00s~0.10s` 瞬移前摇内被硬控打断（`bInterruptFlag=3`），未瞬移未出伤仍会白扣目标 1 层印记与自身蓝量 | `MobaSkill::PlaySkill @ IL_036D..IL_03B3`、`BuffDesc[190300]` |
| **BUG-ORIG-08** | **原版缺陷** | **P2** | 被动 `三生花` (`Buff 190000`) | `bTrigger=15` (`BETT_AttackCount`) 绑定在普攻起手 `OnSkillCasting`（`t=0.00s`）而非弹道出手/命中；玩家在 `<0.13s` 内连续走 A 取消普攻前摇（0 弹道 0 伤害）仍会累加层数并在第 5 次按下瞬间直接给 8.5m 处目标挂上 `Buff 190001` 印记 | `BuffDesc[190000]`、`BuffEffectOneShot::OnMyCastingSkill @ IL_0012..IL_0078` |
| **BUG-ORIG-09** | **原版缺陷** | **P3** | 人机 AI 射程与遗留表配置 | 普攻射程 `8.5m` (`85000`) 远超 2 技能 `印生花` 射程 `4.0m` (`40000`)，通用英雄行为树 `1000` 常停在 `4.5m~8.5m` 站桩平 A 而不贴近放 2 技能；XML 残留 2 个未连线废节点（`skilla02` Node 14、`skilla03` Node 11）；`HeroDesc.astSkinList` 残留 5 个空皮肤 ID `10901..10905`；`PVPShopRecommendDesc` 无专属行（回退通用战士出装） | `SkillDesc[1900001/1900201]`、`AIBattleSetting::GetPvpMobaHeroAIID`、`HeroDesc[90]` |
| **RISK-ONLINE-01** | **联机潜在风险** | **P2** | 印记变量 `"assassincoe"` | `ModifyVarBuffEffectLocal` 将 `"assassincoe"` 按固定键名写入受击目标 `SelfVarMgr`，无施法者 ActorID 作用域；在 **`1914` 克隆大作战**（同队多名吞神童子）或双端镜像局集火同一大小龙时，多名吞神童子会**共享 3 层上限、互抢印记刷新大招，且任一印记到期会清空目标全部层数**（双端一致，**零 Desync**） | `ModifyVarBuffEffectLocal::DoModifyVar @ IL_002B..IL_0078`、`UnDoModifyVar @ IL_0027..IL_0047` |

---

## 二、第 1 轮核查详单：资产、配置表与 SkillFlow 拓扑全量定位

### 2.1 英雄身份、面板成长与资源包清单

- **`HeroDesc` (`wID = 90`)**：
  - `szName = "吞神童子"`，`szAppellation = "格鲁门"`，`szEnName = "gelumen"`，`wPosition = 90`，`bSex = 1`
  - `bType = 2`（`HeroType.EN_HERO_TYPE_SOLDIER` = **战士**；枚举定义：`1=HUMAN_SHIELD 肉盾`，`2=SOLDIER 战士`，`3=WIZARD 法师`，`4=AUXILIARY 辅助`）
  - `bSubTypeNum = 2`，`szSubTypeList = [3 (EN_HERO_SUB_TYPE_TUJIN 突进), 10 (EN_HERO_SUB_TYPE_BAOFA 爆发)]`
  - `bDefaultStar = 11`（3 星初始），`dwPartWareID = 3090`，`dwColorUpWareID = 4101`，`wColorUpScheme = 1`，`wStoneAttrScheme = 1`，`dwVolumeRadius = 10000`
  - `stDefaultSkin = {iSkinID = 1090}`，`astSkinList = [10901, 10902, 10903, 10904, 10905]`
- **`HeroSkinDesc` 与 APK 实体资源包**：
  - `HeroSkinDesc` **仅存在唯一记录 `wSkinID = 1090`**（`wHeroID = 90`，`szName = "吞神童子"`，`szModel = "Prefab/Character/h_lanyancike/h_lanyancike_pre"`，`szUImodel = "Prefab/Character/h_lanyancike_g/h_lanyancike_g_pre"`，`szLowModel = "Prefab/Character/h_lanyancike/h_lanyancike_pre_low"`，`szAudioPath = "gelumen"`）。`10901..10905` 在 `HeroSkinDesc`、`SkinSkillReplaceDesc`、`SkinBuffReplaceDesc` 中均为 **0 条记录**。
  - APK 实体 Bundle：`assets/Res/H_R_90_1090.bytes`、`H_T_90_1090.bytes`、`Hero_Head_90.bytes`、`Hero_Skill_90.bytes`、`char_h_lanyancike.bytes`、`char_h_lanyancike_g.bytes`，以及加载海报与头像 `qmcs.loading.art.head.90`、`qmcs.loading.art.poster.90.1090`；死亡表现 `HeroDisplayInfo[90].szDieeff = "SkillFlow/MonsterDie/gelumen_die"`。
- **PVP 与 PVE 基础属性与成长**：
  - `PVPAttrDesc[90]`（PVP 1 级基础）：`iMaxHP = 849`，`iHPRecovery = 14`（/5s），`iMaxMP = 249`，`iMPRecovery = 18`（/5s），`iAttack = 63`，`iAP = 28`，`iArmor = 21`，`iMagicDef = 33`，`iMoveBaseSpeed = 340`，`iAIAtkCoe = 10000`，`iAIDefCoe = 10000`。
  - `PVPHeroAttrLevelDesc[90]`（PVP 每级成长，万分比定点数）：`iHPLv = 2135100`（+213.51/级），`iAttackLv = 77000`（+7.70/级），`iArmorLv = 64000`（+6.40/级），`iMagicDefLv = 20000`（+2.00/级），`iHPRecoveryLv = 10600`（+1.06/级），`iMPLv = 675000`（+67.50/级），`iMPRecoveryLv = 18200`（+1.82/级），`iAtkSpeedLv = 493`。
  - `RoleAttrDesc[90]` & `RoleAttrLevelDesc[90]`（PVE 闯关成长）：`iMax_Hp = 258 (+25.83/级)`，`iAtk = 43 (+4.31/级)`，`iMagic = 28 (+2.82/级)`，`iArmor = 23 (+2.29/级)`，`iMagic_Def = 27 (+2.68/级)`，`iMove_Base_Speed = 365`；`HeroArmRuleDesc[90]` 六格进阶装备为 `10901..10906`（完整存在）。
- **缺失表项清点**：
  - `PVPShopRecommendDesc`（英雄专属推荐出装）：`wHeroID = 90` 为 **0 行**（实测由 `ArmDataBase::GetRecommendDescList` 自动回退 `bRecommendType = 2` 通用战士 18 条推荐出装：`1403, 1245, 1243, 1241, 1223, 1244`）。
  - `AgainstMachineHeroDesc`、`PVCHeroDesc`、`AsyncArenaRoleHeroDesc`：`0 行`（原版离线随机池未收录 `#90`，由 `v55-merged` 的 `GodxBotRoster` 与 `wemoba-lan` 的 `WemobaLanDetRandom::GetValidHeroCatalog()` 动态纳入全模式可用池）。

### 2.2 全量 `SkillDesc` 技能表（`iRole = 90`，共 13 条）

| `iId` | 技能名 | 模式 (`iUseMode`) | 槽位 (`iCapIndex`) | 目标类型 (`bTargetType`) | 施法距离 (`iDist`) | 冷却 (`iCoolDown`) | 蓝耗 (`iConsume`) | `bDamageType` | 默认阶段 `stDefaultPhase.astEffect` | SkillFlow 路径 |
| :---: | :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :--- | :--- |
| `1900000` | 点敌人（普攻） | `2` (PVE) | `0` | `3` (敌方单体) | `85000` (8.5m) | `6100` (0.61s) | `0` | `0` (物理) | `SET_HURT(bDmgType=0, iPhyCoe=10000, iStealCoe=10000, param[0]=10000)` | `gelumen_Attack01_fire` |
| `1900001` | 点敌人（普攻） | `1` (PVP) | `0` | `3` (敌方单体) | `85000` (8.5m) | `10000` (1.0s) | `0` | `0` (物理) | `SET_HURT(bDmgType=0, iPhyCoe=10000, iStealCoe=10000, param[0]=10000)` | `gelumen_Attack01_fire` |
| `1900100` | 步生花（1技能） | `2` (PVE) | `10` | `2` (方向直放) | `60000` (6.0m) | `80000` (8.0s) | `30` | `1` (法术) | `ADD_BUFF(190100)` + `ADD_BUFF(190101)`（对自身） | `gelumen_skilla01_fire` |
| `1900101..104` | 步生花（Lv1~4） | `1` (PVP) | `10` | `2` (方向直放) | `45000 / 50000 / 55000 / 60000` | `100000` (10.0s) | `30 / 40 / 50 / 60` | `1` (法术) | `ADD_BUFF(190102/103/104/105)` + `ADD_BUFF(190101)`（对自身） | `gelumen_skilla01_fire` |
| `1900105` | 步生花变体（强化普攻） | `3` (通用子技能) | `2` | `3` (敌方单体) | `85000` (8.5m) | `0` | `0` | `0` (物理) | `ADD_BUFF(190001)` + `SET_HURT(bDmgType=0, iPhyCoe=15000, iStealCoe=10000, iCriCoe=0)` | `gelumen_Attack02_fire` |
| `1900200` | 印生花（2技能） | `2` (PVE) | `20` | `3` (敌方单体) | `40000` (4.0m) | `80000` (8.0s) | `30` | `1` (法术) | `ADD_BUFF(190200)` + `ADD_BUFF(190001)` + `SET_HURT(bDmgType=0, iPhyCoe=3600, iSkillCoe=3600, iStealCoe=10000)` | `gelumen_skilla02_fire` |
| `1900201..204` | 印生花（Lv1~4） | `1` (PVP) | `20` | `3` (敌方单体) | `40000` (4.0m) | `100000` (10.0s) | `30 / 40 / 50 / 60` | `1` (法术) | `ADD_BUFF(190200)` + `ADD_BUFF(190001)` + `SET_HURT(bDmgType=0, iPhyCoe=4100, param[1]=70/105/140/175, iStealCoe=10000, iCriCoe=0)` | `gelumen_skilla02_fire` |
| `1900300` | 往生花（大招） | `2` (PVE) | `30` | `3` (敌方单体) | `100000` (10.0m) | `150000` (15.0s) | `60` | `0` (物理) | `SET_HURT(bDmgType=0, iPhyCoe=6400, iSkillCoe=6400, iStealCoe=10000, iCriCoe=1)`；`iPassiveSpellID=1903001` | `gelumen_skilla03_fire` |
| `1900301..302` | 往生花（Lv1~2） | `1` (PVP) | `30` | `3` (敌方单体) | `100000` (10.0m) | `120000` (12.0s) | `60 / 80` | `0` (物理) | `SET_HURT(bDmgType=0, iPhyCoe=7200, param[1]=180/300, iStealCoe=10000, iCriCoe=1)`；`iPassiveSpellID=1903001` | `gelumen_skilla03_fire` |
| `1902000 / 2001` | 三生花（天生被动） | `2` / `1` | `200` | `3` (`bSkillType=1`) | `0` | `0` | `0` | `0` | `ADD_BUFF(190000)` | 无 |
| `1903001` | 往生花（大招附带被动） | `1` (全模式按 ID 索引) | `300` | `5` (自身被动) | `0` | `0` | `0` | `0` | `ADD_BUFF(190300)` | 无 |

### 2.3 全量 `BuffDesc` 表（共 11 条）与 10 份 SkillFlow XML 拓扑

- **`190000`（天生被动 `三生花` 计数器）**：`iBuffTime = -1`，`astEffects = [{bType=12 (BET_ADD_BUFF), bTrigger=15 (BETT_AttackCount), iTriggerParam1=5, iTriggerParam2=5, szTriggerStrParam="showatkno1", iIntParam1=190001, iIntParam3=1 (当前普攻目标)}]`, `astRemove = [{chRemoveType=3 (BR_Death)}]`。
- **`190001`（目标头顶三生花印记，`gelumen_buff01`）**：`iBuffTime = 100000`（10.0s），`bOverlayType = 0`（`BOT_REBUILD` 刷新持续时间），`astEffects = [{bType=67 (BET_SET_VAR_EFFECT), szStringParam1="att", szStringParam2="assassincoe", szStringParam3="att.assassincoe+1", iIntParam3=3 (上限 3 层)}]`, `astRemove = [{chRemoveType=3 (BR_Death)}]`。`gelumen_buff01.bytes` 使用 `<EffectOnActorNodeExtend>` 监听变量 `"assassincoe"`，按 `att.assassincoe == 1 / 2 / 3` 动态切换 `Lanyancike_biaoji_buff_L1 / L2 / L3` 头顶花瓣特效，归 0 时隐藏。
- **`190100 / 190102 / 190103 / 190104 / 190105`（1 技能隐身）**：持续时间分别为 PVE `3.0s`、PVP Lv1 `2.0s`、Lv2 `2.0s`、Lv3 `3.0s`、Lv4 `3.0s`；`astEffects = [{bType=14 (BET_HIDE)}, {bType=13 (BET_REMOVE_BUFF), bTrigger=6 (BETT_SkillCasting), iIntParam1=自身BuffID}]`（发起任意普攻或技能瞬间破隐）。
- **`190101`（1 技能强化普攻切换，`gelumen_buff02`）**：`iBuffTime = 50000`（5.0s），右手挂载 `Lanyancike_skilla01_buff`；`astEffects = [{bType=6 (BET_ATTR_CHANGE), iIntParam1=59 (EN_ATTR_NORMAL_VARIANT), iIntParam2=2 (+2 -> iCapIndex=2 即 1900105)}, {bType=6, bTrigger=19 (BETT_QianYao_OVER), iTriggerParam1=1, iIntParam1=59, iIntParam3=1}]`；`astRemove = [{chRemoveType=12 (BR_QianYao_Finish), iParams1=1}, {chRemoveType=3 (BR_Death)}]`。
- **`190200`（2 技能封魔检测，`gelumen_buff03`）**：`bCategory = 2`（负面），`iIsControl = 1`，`iBuffTime = 50000`（5.0s），**`chRemovecnt = 0`（无移除条件！）**；`astEffects = [{bType=12 (BET_ADD_BUFF), bTrigger=41 (BETT_SkillCastingBefore), iIntParam1=190201, iIntParam2=2}]`。
- **`190201`（2 技能触发眩晕，`gelumen_buff04`）**：`bCategory = 2`，`iContrlType = 1`，`iIsControl = 1`，`iBuffTime = 20000`（2.0s）；`astEffects = [{bType=45 (BET_DIZZY)}]`。
- **`190300`（大招印记检测重置 CD）**：`iBuffTime = -1`，`astEffects = [{bType=104 (BET_RESET_SPELLCD_EFFECT), bTrigger=7 (BETT_SkillCasted), iTriggerParam1=2, iTriggerParam2=30, szTriggerStrParam="tar.assassincoe>0", iIntParam1=30}, {bType=67 (BET_SET_VAR_EFFECT), bTrigger=7, iTriggerParam1=2, iTriggerParam2=30, szTriggerStrParam="tar.assassincoe>0", szStringParam1="tar", szStringParam2="assassincoe", szStringParam3="tar.assassincoe-1"}]`。
- **10 份 SkillFlow XML 连线摘要**：
  - `gelumen_Attack01_fire.bytes` / `gelumen_Attack02_fire.bytes`：`StartNode(0) -> SoundNode(7) & RandomSelect(11, count=3) -> NormalAttack(5: attack01 / 10: attack02 / 9: attack03, mWaitTimeDamage=1300, mWaitTimeQianYao=2500, mWaitTimeFinish=12000, bDynamicQianyao=False).mDamageOut -> SpeedEffect(6, movingSpeed=200000 [20m/s]).logicReach -> HurtNode(4, phase=0) & SoundNode(8)`（注：XML 的 `<TemplateVar>` 中残留了复制自风暴天使皮肤的未引用默认变量，`skilla03` 中残留了复制自暗影舞者/天舞的未引用默认变量，运行期无节点引用，不影响逻辑）。
  - `gelumen_skilla01_fire.bytes`：`StartNode(0) -> SoundNode(3) & Effect(31, H_douzhanshen_skilla02_fire) & NormalAttack(34, bDynamicQianyao=True, mWaitTimeDamage=0).mDamageOut -> SetDirTransform(32, mSetTypeParam=0, mOffset=50000) -> HeroTimeMove(22, mIsSpeedMove=True, mSpeed=400000 [40m/s], isJudgeObstruct=False)`；`mStartFlyOut -> Effect(21) & PlayAnim(30, spell01_start)`；`output -> SetDynamicQianYao(29) & PlayAnim(33, spell01_end) & HurtNode(8, behitName=Attacker, phase=0) -> ShakeCamera(24)`。
  - `gelumen_skilla02_fire.bytes`：`StartNode(0) -> SoundNode(13) & NormalAttack(10, mWaitTimeDamage=2500, mWaitTimeQianYao=5500, mWaitTimeFinish=10000).mDamageOut -> SpeedEffect(6, movingSpeed=280000 [28m/s]).logicReach -> HurtNode(4, behitName=Target, phase=0) -> ShakeCamera(12)`（另有孤立未连线废节点 `Node 14 <HurtNode behitName=Attacker phase=1>`）。
  - `gelumen_skilla03_fire.bytes`：`StartNode(0) -> SoundNode(12) & NormalAttack(1, bDynamicQianyao=True, mWaitTimeDamage=1000, mWaitTimeFinish=5000, anim=spell03)`；`mOnStartOut -> Transparent(2, timeLen=0, 1->0)`；`mDamageOut (0.10s) -> GetPositionRoleToward(9, deltaDist=20000, backOfHit=True, rotToHit=True)`；`9.onStart -> Transparent(4, timeLen=2000, 0->1)`；`9.setSucc -> TeleportNode(8, dest=backPos, setRot=True).mOnOut -> Effect(6) & SetDynamicQianYao(13) & HurtNode(5, behitName=Target, phase=0)`；`1.mFinishOut (0.50s) -> ActorAutoNormalAttack(10, enable=True)`（另有孤立未连线废节点 `Node 11 <HurtNode behitName=Attacker phase=1>`）。

---

## 三、第 2 轮 & 第 3 轮核查详单：分类实证分析

### 3.1 `确认正常` 的核心子系统与补丁兼容性（经第 3 轮字节码复核剔除伪阳性）

1. **三生花印记叠加、刷新与死亡清零闭环（单吞神童子对局 100% 正常）**：
   - `MAMI_Logic.ModifyVarBuffEffectLocal::DoModifyVar @ IL_002B..IL_0078` 针对 `szStringParam2 == "assassincoe"` 专门编写了硬编码特判：将 `Buff 190001` 上的 `"att"` 强制重定向至受击者 `this.owner`，并在 `BOT_REBUILD` 同 ID 覆盖刷新时（`isOverlay == true`）**保留原有层数并 `+1`，通过 `iIntParam3 = 3` 严格封顶 3 层**；10 秒到期或目标阵亡（`BR_Death = 3`）触发 `UnDoModifyVar @ IL_0027..IL_0047` 时，将 `assassincoe` 精确归 `0`，`EffectOnActorNodeExtend` 同步隐藏头顶花瓣特效，无特效残留或内存泄漏。
2. **大招附带被动 `1903001` 在 PVE 闯关/挑战与 PVP 全模式均正常生效**：
   - 虽然 `SkillDesc[1903001].iUseMode = 1`，但复核 `Moba.PassivitySkillContainer_Imp::AddPassivity @ IL_0047 -> DoAddPassivity @ IL_0064 -> ActorDataBase::GetSkill(1903001) @ IL_0015` 证实：`ActorDataBase.mobaSkillData` 按主键 `iId` 全量装载所有 `SkillDesc`，不过滤 `iUseMode`；因此 PVE 大招 `1900300` 通过 `iPassiveSpellID = 1903001` 同样能正常挂载 `Buff 190300` 并触发刷新大招冷却。
3. **大招击杀带印记目标不会吞刷新**：
   - 因 `Buff 190300` 绑定在 `MobaSkill::PlaySkill @ IL_03B3`（`t = 0.00s`），早于 `t = 0.10s` 的 `HurtNode(5)` 伤害致死结算，即使大招一刀击杀满血/残血带标敌人（触发目标 `BR_Death` 清空 `assassincoe`），大招 CD 也已在 `t = 0.00s` 完成重置，不会出现“斩杀目标反而进 12s CD”的恶性问题。
4. **1 技能穿墙防卡死与隐身破隐逻辑正常**：
   - `HeroTimeMove`（`isJudgeObstruct = False`）允许穿过峡谷薄墙，并在 `OnEndMove @ IL_0055` 调用 `MeshMapMgr::GetPositionAround(out pos, 20f)` 将落点吸附至合法 NavMesh 网格，随后 `OnEnd @ IL_001C` 恢复 `MoveAgentEnable()`，不会卡进墙体死区。
   - 隐身 `Buff 190100/190102..105` 在发起任意普攻或主动技能时（`BETT_SkillCasting = 6`）通过 `RemoveBuff` 立即破隐，死亡时由 `ActorBuffMgr` 正常回收 `HideEffect` 隐身状态。
5. **现有补丁（`WemobaPatcher` + `WemobaLanRuntime` + `v55-merged`）100% 兼容且无误伤**：
   - **宝石预设职业匹配（实测排除伪阳性）**：反序列化 `PreciousStoneDesc.bytes` 实测确认，吞神童子 `HeroDesc.bType = 2`（`EN_HERO_TYPE_SOLDIER`）在 `LanHooks::ReadVersusStoneScheme`（`idx = heroType - 1 = 1`）中精确命中 `LoadingArtwork.GemDefaults[1] = "2029 2069 2099 2019 2049 2059"`——对应**物理攻击 (`202X`) + 护甲穿透 (`206X`) + 物理吸血 (`209X`) + 最大生命 (`201X`) + 护甲 (`204X`) + 法抗 (`205X`)**（单机 AI 9 级套、联机全员公平 5 级套 `2025..2055`），与吞神童子纯物理刺客属性 100% 契合；且 `WemobaPatcher` Feature F 已修复冷启动 `HeroData/ActorInfo::InitHeroDataStoneAttibute` 的 `wID` 传参，零帧同步失步隐患。
   - **占位皮肤 `10901..10905` 防崩溃过滤**：`WemobaLanDetRandom::IsValidSkinForHero`、`ResolveHeroSkins` 与 `PickRandomNonDefaultBotSkin` 均强制校验 `HeroSkinMgr.GetSkinDesc(skinId) != null`（以及 `GetOwnSkinList()`），5 个无表项无模型包的占位 ID 被 100% 过滤回退至 `0`（原皮 `1090`），单机 8 模式人机、离线竞技场与异地联机均不会选出空模型皮肤。
   - **普攻 `RandomSelect` 确定性随机与渲染帧隔离**：普攻与强化普攻均含 `<RandomSelect randomCount='3'>`，已被 `WemobaPatcher` `H-12` 替换为 `LanHooks::DetRangeInt`；逻辑帧走独立 `_auxLogicRand`，渲染帧走 `BeginVisualOnlyScope()` 隔离的 `_visualOnlyRand`，既保证联机双端三段挥砍动作一致，又绝不干扰 `battle.m_BattleRand` 暴击随机数流。
   - **帧同步施法朝向与锁敌同步**：`WemobaLanLockstepDriver` 已补传 `PlaySkill.dir.z`（`encoded.t7`，确保 1 技能 `步生花` 纵向冲刺双端完全一致）并在 `cmd_id = 4` 前置同步 `cmd_id = 7`（`curAim`，确保普攻、2 技能与大招锁敌目标双端完全一致）。

---

### 3.2 `原版缺陷` 逐项字节码深度实证（共 9 项）

#### `[BUG-ORIG-01]`（P0）2 技能 `印生花` (`Buff 190200`) 5 秒内无限重复触发 2 秒眩晕 + 未能打断触发眩晕的当次敌方技能
- **技能描述承诺**：“对目标释放一个封魔法术造成伤害的同时目标增加一层标记，法术检测对方英雄是否释放技能，如果对方释放技能则眩晕2秒。”
- **字节码根因 A（5 秒内不消耗封魔 Buff，无限连晕）**：
  1. `BuffDesc[190200]` 配置 `iBuffTime = 50000`（5.0s），`chRemovecnt = 0`（无任何提前移除条件），`astEffects[0]` 为 `bType = 12 (BET_ADD_BUFF), bTrigger = 41 (BETT_SkillCastingBefore), iTriggerParam1 = 0, iIntParam1 = 190201`。
  2. 在 `MAMI_Logic.BuffEffectOneShot::InitHandler @ IL_0024..IL_020F` 中，`switch` 索引 `41`（`BETT_SkillCastingBefore`）与索引 `16`（`BETT_OnlySkillCasting`）跳转到同一代码块 `IL_020F`：将 `mMaxSkillCount` 设为 `effectDesc.iTriggerParam1`（即 `0`），并将 `OnMyCastingSkill` 注册到受击者 `ActorBehavior.OnSkillCasting`。
  3. 在 `MAMI_Logic.BuffEffectOneShot::OnMyCastingSkill @ IL_00D2..IL_0123` 中，只要受击英雄施放主动技能（`10 <= iCapIndex <= 40`），当 `mMaxSkillCount == 0` 时直接无条件调用 `OnOnlyCastingSkillTrigger` -> `AddNewBuffOneShotLocal::ApplyNewBuff` 给受击者挂上 `Buff 190201`（2 秒眩晕），**全程既不限制触发次数（`mMaxSkillCount == 0`），也不移除 `Buff 190200`**。
  4. **实战恶果**：敌方中 2 技能后放第 1 个技能被晕 2 秒（若有 35%~60% 韧性鞋/天赋则仅晕 0.8~1.3 秒，或用净化解掉 `190201`），醒来后只要仍在 5 秒封魔期内，再按任何主动技能会**立刻第 2 次、第 3 次被晕 2 秒**，单技能最高可打出 4~6 秒硬控。
- **字节码根因 B（触发眩晕的当次敌方技能未被拦截，边晕边把技能放出来）**：
  1. 在 `Moba.Skill.MobaSkill::PlaySkill(SkillTriggerParam, bool)` 中，`CanCast()` 仅在函数最开头 `IL_0007` 检查一次；随后在 **`IL_0087`** 调用 `owner.behavior.TriggerSkillCasting(this, param)`——此时 `Buff 190200` 同步给该英雄挂上 `Buff 190201`（`ChangeActorStateBuff(Vertigo)::OnEnter @ IL_0007` 置位 `ActorStateType` 眩晕/禁魔引用计数）。
  2. 但 `PlaySkill` 在 `IL_0087` 之后**没有任何状态复检**，径直执行到 `IL_02B4` 调用 `SkillFlowMgr::ParseAndPlaySkillFlowByLowerName` 启动敌方本次技能的 `SkillFlow`、在 `IL_02E7` 挂入 `AddFlow`、并在 `IL_036D..IL_0373` 扣除冷却与蓝耗！
  3. 尽管敌方 `LogicMovement::SetMobaSkillState @ IL_0055` 因处于眩晕态拒绝切换至攻击状态机，但已加入 `SkillFlowMgr` 的技能流节点（`SNAttack::OnFrameUpdate -> LogicEnterDamage`、弹道、AOE 或自身 Buff）仍会按帧推进直至释放完毕，形成“敌人头顶冒出眩晕圈站在原地，手里技能弹道/伤害却照常砸出来”的反直觉 Bug。

#### `[BUG-ORIG-02]`（P1）1 技能 `步生花` 位移距离在 XML 锁死 5.0m（无视 Lv1~Lv4 `4.5m -> 6.0m` 成长），且冲刺结束才结算隐身与强化普攻 Buff
- **字节码根因**：
  1. `SkillDesc[1900101..1900104]` 明确设计了随技能等级成长的冲刺距离：`iDist` 与 `iRange` 依次为 Lv1 `45000` (4.5m) -> Lv2 `50000` (5.0m) -> Lv3 `55000` (5.5m) -> Lv4 `60000` (6.0m)（PVE `1900100` 为 `60000` 6.0m）。
  2. 但 `gelumen_skilla01_fire.bytes` 的 Node 32 `<SetDirTransform>` 配置了 `mSetTypeParam = 0, mOffset = 50000`。反编译 `Moba.Skill.SetDirTransform::GetTargetPos @ IL_0094..IL_019E` 可见：当 `mSetTypeParam != 1` 时，仅取 `(Target - Attacker)` 的单位方向向量乘以硬编码的 `mOffset = 50000`，**完全丢弃 `SkillDesc.iDist` 与摇杆落点距离**，导致全等级实际位移恒为 **5.0m**（1 级比指示器多冲 0.5m，3 级少冲 0.5m，4 级与 PVE 少冲整整 1.0m，可能因此穿不过 5.5m~6.0m 厚墙）。
  3. 同时，负责挂载隐身 `Buff 190100/102..105` 与强化普攻 `Buff 190101` 的 `Node 8 <HurtNode phase=0 behitName=Attacker>` 连在 `HeroTimeMove(22).output`（5.0m / 40m/s = `0.125s` 冲刺落地出口）而非起手出口，而技能描述为“进入隐身状态，并冲刺一段距离”；冲刺途中前 2 个逻辑帧不仅完全可见，一旦撞上硬控技能被打断（`bInterruptFlag = 3`），10 秒 CD 与蓝耗已在起手 `t = 0.00s` 扣除，却**既无隐身也无强化普攻**。

#### `[BUG-ORIG-03]`（P1）1 技能强化普攻 `步生花变体` (`1900105`) 可在 `0.133s ~ 0.25s` 窗口内通过放技能取消前摇实现「单次 1 技能连发多枚 150% AD + 叠标弹道」
- **字节码根因**：
  1. `Buff 190101` 通过 `EN_ATTR_NORMAL_VARIANT (59) = +2` 将普攻临时替换为 `1900105`，并仅在收到 `BETT_QianYao_OVER (19)` / `BR_QianYao_Finish (12)`（或死亡/5s 超时）时才恢复普通普攻并移除自身。
  2. 在 `gelumen_Attack02_fire.bytes` 的三个普攻节点（Node 5/9/10）中：`bDynamicQianyao = False`，弹道发射时刻 `mWaitTimeDamage = 1300`（**0.13s**，15Hz 第 2 帧 `1332 >= 1300` 触发 `LogicEnterDamage -> SpeedEffect(6)`），而前摇完成时刻 `mWaitTimeQianYao = 2500`（**0.25s**，15Hz 第 4 帧 `2664 >= 2500` 才触发 `LogicEnterQiaoYao`）。
  3. 反编译 `Moba.Skill.SNAttack::OnEnd @ IL_0001 -> LogicEnterFinish @ IL_0000..IL_0011` 证实：当技能流在第 2~3 帧（`0.133s ~ 0.200s`，弹道已脱手飞出、前摇尚未到 `0.25s`）因玩家秒接 2 技能 `印生花`、大招 `往生花` 或被敌方控制打断而终止时，`LogicEnterFinish` **仅在 `bDynamicQianyao == true` 时才会补调 `LogicEnterQiaoYao()`**；因 `bDynamicQianyao == false`，`LogicMovement::OnFinishQianyaoImpl` 全程不触发！
  4. **实战恶果**：第 1 枚 `1900105` 强化普攻弹道照常命中造成 **150% AD 物理伤害（可暴击达 300% AD）+ 1 层三生花印记**，同时 `Buff 190101` 毫发无损地保留在身上，紧接着平 A 可**再次打出第 2 发（若再接另一技能打断甚至第 3 发）150% AD + 叠标强化普攻**，单套爆发轻松溢出并瞬间叠满 3 层印记连刷 3 次大招。

#### `[BUG-ORIG-04]`（P1）2 技能 `印生花` 表头 `bDamageType = 1`（法术）与效果层 `bDmgType = 0`（物理 + 可暴击）配置撕裂
- **字节码根因**：
  1. `SkillDesc[1900200..1900204]` 表头设 `bDamageType = 1`（`EN_DAMAGETYPE_MAGIC`），文案明确写“对目标释放一个封魔法术”，但 `stDefaultPhase.astEffect[2]` (`SET_HURT`) 中 `bDmgType = 0`（物理）、`iPhyCoe = 4100`（PVP）/ `3600`（PVE）、`iStealCoe = 10000`（物理吸血）、`iCriCoe = 0`。
  2. 反编译 `Moba.Skill.DoHurtEffect::InitInput @ IL_00E2..IL_00E9` 与 `MAMI_Logic.DamageCalculator::CriRate @ IL_0000..IL_0013` 证实：
     - 实际伤害类型完全取决于 `SkillEffect.bDmgType`（`0` = 物理），走护甲减免 `ArmorCoe()` 与物理吸血 `PhyHpSteal()`；
     - `DamageCalculator::CriRate` 的暴击屏蔽开关是 **`if (input.iCriCoe > 0) return 0L;`**（例如大招 `往生花` 填了 `iCriCoe = 1` 禁止技能暴击），而 2 技能漏填 `iCriCoe = 0`，使得这发指向性技能**可以按英雄暴击率打出 200%+ 物理暴击**；
     - 与此同时，`ActorBehavior` 记录伤害统计 `OneDamage.damageType`（`ac.il:276172 @ IL_0303`）读的却是 `MobaSkillData.damageType = 1`（法术），造成面板标签/死亡回放显示法术伤害、实际结算却是可暴击物理伤害的双重矛盾。

#### `[BUG-ORIG-05]`（P2）大招 `往生花` 节点 2 `<Transparent timeLen='0'>` 除零产生 `-Infinity / NaN` 污染材质透明度，且提前销毁轨道导致瞬移前闪现显形
- **字节码根因**：
  1. `gelumen_skilla03_fire.bytes` 中，起手 `NormalAttack(1).mOnStartOut`（`t = 0.00s`）触发 `Node 2 <Transparent timeLen='0' startValue='1' endValue='0'>`（默认 `track = 1321`），本意是在 `0.00s ~ 0.10s` 前摇期间令英雄隐去身形，待 `t = 0.10s` 瞬移时由 `Node 4 <Transparent timeLen='2000' startValue='0' endValue='1'>`（同样默认 `track = 1321`）在 0.2s 内渐显。
  2. 反编译 `Moba.Skill.Transparent::OnStart @ IL_007F..IL_009B`：`V_2 = IntD4ToFloatD3(0) = 0f`，直接执行 `(0f - 1f) / 0f` 得到 `deltaValue = -Infinity`！若同帧执行 `OnGraphicUpate(0f)`，算出 `1f + (-Infinity * 0f) = NaN`，`Mathf.Clamp(NaN, 0f, 1f)` 仍返回 `NaN`；传入 `MtlEffEntry::UpdateTransparent @ IL_0022..IL_008A` 后，`V_0 = 1f * NaN = NaN` 触发无序浮点跳转 `ble.un 0.95f`，切换透明 Shader 并将 `NaN` 写入材质 Alpha。
  3. 到第 1 个 15Hz 逻辑帧（`t = 0.066s >= timeLen 0`），Node 2 立即完结并调用 `OnEnd -> RemoveTransparentTrack(1321)`，使英雄在 `t = 0.066s ~ 0.10s` 瞬移前**重新恢复 100% 不透明**，出现“闪一下透明 -> 原地显形 -> 突然瞬移再渐显”的视觉穿帮。

#### `[BUG-ORIG-06]`（P2）大招 `往生花` 瞬移至目标身后时朝向背对目标（`GetPositionRoleToward.rotToHit` 未实现）
- **字节码根因**：`gelumen_skilla03_fire.bytes` Node 9 `<GetPositionRoleToward>` 虽在 XML 中配置了 `backOfHit = 'True', rotToHit = 'True', deltaDist = '20000'`，但反编译 `Moba.Skill.GetPositionRoleToward::OnStart @ IL_002F..IL_00E1` 证实该方法**完全没有读取 `rotToHit` 字段**；紧接着 Node 8 `Moba.Skill.TeleportNode::DoTeleport @ IL_001B..IL_0062` 在 `setRot == true` 时将角色朝向设为 `(backPos - oldAttackerPos).NormalizeD4()`。当吞神童子从敌人正面突袭瞬移到敌人背后 2.0m 处时，位移向量指向敌人背后外侧，导致吞神童子**背朝敌人对着空气播放 `spell03` 挥砍动作**，直到 `0.50s` `mFinishOut` 触发 `ActorAutoNormalAttack` 才转回身。

#### `[BUG-ORIG-07]`（P2）大招 `往生花` 前摇 `0.00s ~ 0.10s` 内被打断仍提前扣减目标 1 层印记
- **字节码根因**：`Moba.Skill.MobaSkill::PlaySkill @ IL_036D..IL_03B3` 在技能按下起手 `t = 0.00s` 即调用 `DoSkillCD()` 与 `TriggerSkillCastFinished`，立刻触发 `Buff 190300`（`BETT_SkillCasted = 7`）重置大招 CD 并执行 `tar.assassincoe - 1`；而瞬移与伤害均位于 `0.10s`（`mWaitTimeDamage = 1000`）。若在 `0.00s ~ 0.10s` 之间被硬控打断（`bInterruptFlag = 3`），吞神童子未发生位移也未造成伤害，但目标头顶已白白损失 1 层三生花印记。

#### `[BUG-ORIG-08]`（P2）被动 `三生花` (`Buff 190000`) 在普攻起手 `t = 0.00s` 计数，走 A 取消普攻可零弹道空刷印记
- **字节码根因**：`Buff 190000` 使用 `bTrigger = 15`（`BETT_AttackCount`），在 `MAMI_Logic.BuffEffectOneShot::OnMyCastingSkill @ IL_0012..IL_0078`（即 `MobaSkill::PlaySkill @ IL_0087` 普攻起手 `t = 0.00s`）立刻执行 `mNowAttackCount++` 并在第 5 次直接对 `specifiedTarget` 挂载 `Buff 190001`。由于普攻弹道要到 `0.13s`（第 2 逻辑帧）才生成，玩家可通过快速移动取消普攻前摇（`< 0.13s`）无伤刷满计数并在 8.5m 外瞬发挂标。

#### `[BUG-ORIG-09]`（P3）普攻 `8.5m` 与 2 技能 `4.0m` 射程倒挂影响人机 AI 连招积极性 + 少量无害配置残留
- **实证细节**：
  - 普攻 `1900000/1900001` 与强化普攻 `1900105` 射程高达 `85000`（**8.5m**），大招 `100000`（**10.0m**），而核心控制与叠标技能 2 技能 `印生花` 射程仅 `40000`（**4.0m**）。`AIBattleSetting::GetPvpMobaHeroAIID(90)` 返回通用英雄行为树 `1000`（竞技场 `1020`、大乱斗 `1030`、闯关 `2000`），通用追击节点在进入普攻射程（`8.5m`）后即停步输出，导致 AI 吞神童子在中距离频繁站桩平 A，只有大招切入敌后（距目标 `2.0m`）或被近身时才会释放 `4.0m` 的 2 技能。
  - `gelumen_skilla02_fire.bytes` Node 14 与 `gelumen_skilla03_fire.bytes` Node 11 为无入边孤立 `<HurtNode phase='1'>` 废节点（无 `SkillPhase` 1，运行期零触发）；`HeroDesc.astSkinList` 含 `10901..10905` 空皮肤 ID（已被 `HeroSkinMgr.GetSkinDesc != null` 安全拦截）；`PVPShopRecommendDesc` 缺专属行（已安全回退通用战士 6 神装）。

---

### 3.3 `联机潜在风险` 深度评估（共 1 项，零帧同步失步）

#### `[RISK-ONLINE-01]`（P2）印记变量 `"assassincoe"` 未按施法者隔离——克隆大作战（`1914`）及镜像对局多吞神童子共享/互抢印记
- **字节码实证**：
  - `MAMI_Logic.ModifyVarBuffEffectLocal::DoModifyVar @ IL_002B..IL_0078` 读写的是**受击目标实例** `owner.selfVarMgr` 中固定名称为 `"assassincoe"` 的整型变量（无 `giver.ActorId` 前缀或字典隔离），且 `Buff 190001` 的 `bOverlayType = 0`（`BOT_REBUILD`）按 BuffID 覆盖；大招被动 `Buff 190300` 的 RPN 条件 `"tar.assassincoe > 0"` 与扣减 `"tar.assassincoe - 1"` 同样直接操作该共享变量。
- **联机帧同步安全性结论**：
  - **绝不引发帧同步 Desync**：`SelfVarMgr` 完全运行在权威 15Hz 逻辑帧内，蓝红双端执行顺序与变量值 100% 比特级一致。
- **多吞神童子同场交互异常（`1914` 克隆模式同队 5 名吞神童子，或常规镜像局双方吞神童子同打大小龙）**：
  1. 同一目标身上的印记总上限被多名吞神童子共用锁死在 `3` 层；
  2. 队友吞神童子 B 对队友 A 刚挂上印记的敌人放大招，会直接消耗该印记刷新 B 的大招，导致随后飞扑过去的队友 A 大招无法刷新（陷入 12s CD）；
  3. 任一 `Buff 190001` 实例触发 `UnDoModifyVar` 时会将 `"assassincoe"` 直接置 `0`，清空其他吞神童子刚叠上的层数。

---

## 四、第 3 轮交付：最小外科手术式修复蓝图（仅方案设计，待拍板后实施）

> 说明：以下修复方案均按「最小侵入、零跨模块泛型 MethodSpec、100% 帧同步确定性」原则设计，区分**必选高收益修复（P0/P1）**与**可选体验打磨（P2/P3）**，可在不重打包几十 MB Unity AssetBundle 的前提下，全部通过 `WemobaPatcher.cs` + `LanHooks.cs`（内存态 `ResDB` / `SkillFlowTemplate` 修正与极小 IL Hook）干净落地。

### 4.1 `[BUG-ORIG-01]`（P0）修复 2 技能 `印生花` 无限连晕与未打断敌方当前施法
- **目标行为**：5 秒封魔期内，敌方英雄首次释放主动技能时**触发 1 次 2 秒眩晕后立即消耗移除 `Buff 190200`**（不再 5 秒内无限连晕），且**真正打断/阻止敌方该次触发眩晕的技能释放**。
- **外科手术点**：
  1. **限制单次触发并自动移除 `Buff 190200`**（内存态修正 `BuffDescCompress[190200]` 或拦截 `BuffEffectOneShot::OnMyCastingSkill`）：
     - 在 `GameDataMgr` 加载完成后（或 `LanHooks` 静态初始化表修正钩子中），将 `BuffDescCompress`（`iId = 190200`）的 `astEffects[0].iTriggerParam1` 由 `0` 改为 `1`（使 `BuffEffectOneShot::InitHandler @ IL_021E` 设置 `mMaxSkillCount = 1`，最多触发 1 次），或在其触发挂载 `Buff 190201` 后立即调用 `owner.buffMgr.RemoveBuff(190200)`（移除头顶封魔特效 `gelumen_buff03`）。
  2. **眩晕生效后立即中止本次正在启动的 `PlaySkill`**：
     - 在 `Moba.Skill.MobaSkill::PlaySkill(SkillTriggerParam, bool)` 的 **`IL_008C`**（紧接 `IL_0087: callvirt ActorBehavior::TriggerSkillCasting` 之后、`ParseAndPlaySkillFlowByLowerName` 之前），由 `WemobaPatcher` 织入 1 条布尔守卫调用 `LanHooks::ShouldAbortPlaySkillAfterCastingTrigger(MobaSkill this, SkillInfoCarrier V_0)`：
     - 若 `this.owner != null && this.owner.attrib != null && (this.owner.attrib.GetState_Client(ActorStateType.EN_ACTOR_STATE_VERTIGO /*5*/) || this.owner.attrib.GetState_Client(ActorStateType.EN_ACTOR_STATE_DISABLE_ALL_SKILL /*4*/))`（且 `this.skillData.StatusChange == 0` 非解控技能），则回收 `V_0.DeleteThis()`（并视设计意图决定是否先调 `DoSkillCD()/DoSkillConsume()` 吞掉其技能或直接中止施法）后立即 `ret`，彻底杜绝“被晕在原地却把技能弹道砸出来”。

### 4.2 `[BUG-ORIG-02]`（P1）修复 1 技能 `步生花` 冲刺距离随等级 `4.5m -> 6.0m` 成长 & 起手即进隐身/强化普攻
- **外科手术点**：
  1. **恢复 Lv1~Lv4（`4.5m / 5.0m / 5.5m / 6.0m`）真实位移距离**：
     - 在 `Moba.Skill.SetDirTransform::GetTargetPos`（`IL_0094..IL_019E`）或 `SkillFlowTemplate` 加载 `gelumen_skilla01_fire` 时：当所属技能 `carrier.mobaSkill.skillData.iRole == 90 && iCapIndex == 10`（`1900100..1900104`）时，将位移距离 `mOffset` 动态取自 `carrier.mobaSkill.skillData.iDist`（Lv1=`45000`, Lv2=`50000`, Lv3=`55000`, Lv4=`60000`, PVE=`60000`），使实际冲刺距离与各等级技能指示器 1:1 严丝合缝。
  2. **（可选优化）起手即享隐身防空耗**：将 `gelumen_skilla01_fire` 模板中 `Node 8 <HurtNode phase=0>` 的输入连接从 `HeroTimeMove(22).output` 改接到 `HeroTimeMove(22).mStartFlyOut`（起飞瞬间挂载隐身与 `190101`，对齐文案“进入隐身状态，并冲刺一段距离”）。

### 4.3 `[BUG-ORIG-03]`（P1）修复 1 技能强化普攻 `步生花变体` (`1900105`) 取消后摇白嫖多发强化普攻
- **外科手术点**：
  - 方案 A（最精准、零全局副作用）：在 `Moba.Skill.SNAttack::LogicEnterDamage()`（`ac.il:1452635 @ IL_001B` 发射 `mDamageOut` 弹道之后），若当前技能为 `iSkillId == 1900105`（`gelumen_Attack02_fire` 弹道已实际生成飞出），立即同步调用 `this.LogicEnterQiaoYao()`（内部有 `bEnterQiaoYao` 幂等布尔锁，不会在 `0.25s` 重复触发），确保**只要强化普攻弹道一脱手，`Buff 190101` 必然立刻核销退回普通普攻**，同时完全保留 `0.133s` 出手后秒接 2 技能 / 大招的流畅连招手感！

### 4.4 `[BUG-ORIG-04]`（P1）统一 2 技能 `印生花` 伤害类型与暴击标记
- **外科手术点（二选一，建议选方案 A 保持物理刺客出装收益一致）**：
  - **方案 A（保持物理伤害定位，修正暴击与标签一致性）**：在内存态 `MobaSkillData` 初始化（`1900200..1900204`）时，将 `MobaSkillData.damageType` 修正为 `DamageType.Phy (0)`（与 `41% AD` 物理加成、护甲穿透宝石及物理装备收益一致），并将 `skillPhase[0].skillEffects[2].iCriCoe` 由 `0` 设为 `1`（与大招 `往生花` 保持一致，禁止指向性技能意外暴击）。
  - **方案 B（严格按文案“封魔法术”改为法术伤害）**：将 `1900200..1900204` 的 `skillPhase[0].skillEffects[2].bDmgType` 由 `0` 改为 `1`（物理加成、法术伤害，自动走法抗结算且不触发物理暴击）。

### 4.5 `[BUG-ORIG-05]` & `[BUG-ORIG-06]`（P2）修复大招 `往生花` 透明度除零 `NaN`/提前显形与瞬移背对目标
- **外科手术点**：
  1. **防 `NaN` + 修复大招前摇隐去表现**：
     - 在 `Moba.Skill.Transparent::OnStart @ IL_007F` 增加防御判断：当 `timeLen <= 0` 时直接令 `deltaValue = 0f` 并应用 `endValue`（全局消除所有技能 `timeLen = 0` 的 `-Infinity / NaN` 材质污染）；同时对 `gelumen_skilla03_fire` 的 `Node 2 <Transparent>` 将 `timeLen` 修正为 `1000`（`0.10s`，或 `startValue = 0, endValue = 0, timeLen = 1000`），使其完整覆盖 `0.00s ~ 0.10s` 瞬移前摇且不与 `t = 0.10s` 启动的 `Node 4` 抢删 `track = 1321`。
  2. **修复瞬移身后朝向面向目标**：
     - 在 `Moba.Skill.TeleportNode::DoTeleport @ IL_001B..IL_0062` 中，当所属流程为 `gelumen_skilla03_fire`（或上游存在 `GetPositionRoleToward` 且 `rotToHit == true`）时，将朝向向量由 `(destPos - oldAttackerPos)` 改为 `(targetActor.position - destPos).NormalizeD4()`，使吞神童子瞬移到敌人背后 2.0m 处时**正面朝向敌人后背挥出大招刀光**。

### 4.6 `[BUG-ORIG-07]`、`[BUG-ORIG-08]` & `[RISK-ONLINE-01]`（P2 可选进阶加固）
- **大招与被动结算时点加固（可选）**：若希望严格防止 `0.00s ~ 0.10s` 被打断白扣印记或走 A 空刷被动，可将 `Buff 190000` 的触发器 `bTrigger` 由 `15`（`BETT_AttackCount`，起手触发）调整为 `19` 计数或普攻命中触发（`BETT_NormalHit = 21`）；大招 `1900300..302` 保持 `0.00s` 重置或移至 `TeleportNode` 落地帧结算。
- **克隆模式 `"assassincoe"` 按施法者隔离（可选，仅改善 `1914` 克隆大作战多吞神童子体验）**：在 `ModifyVarBuffEffectLocal` 与 RPN `"tar.assassincoe"` 求值处，当 `giver != null` 时读写带施法者后缀的内部键 `"assassincoe_" + giver.battleActor.ActorId`（同步刷新最大层数到 `"assassincoe"` 供头顶 1~3 瓣花特效显示），即可在 `1914` 克隆模式中让 5 名吞神童子各自独立叠标、独立刷新大招且 100% 保持双端帧同步一致。
