# `v55-merged` 人机 AI 难度档位、战术参数与异地联机 100% 确定性智能增强审计报告

> **审计基座**：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk` -> `assets/bin/Data/Managed/Assembly-CSharp.dll`（反汇编总行数 `1,773,911` 行）与 `Assembly-CSharp-firstpass.dll`  
> **审计边界**：严格只读审计，未修改 `wemoba-lan/client-patch/` 任何源码或任何 `.apk`，未扫描 `.bytes` / `sharedassets*` 二进制资源包。

## 一、执行摘要（核心结论先行）

1. **为什么当前单机与联机人机普遍“发呆、把大招砸小兵、中期装备落后被碾压”？**
   - 原版 `Moba.BevAI_LVL` 共定义 **5 档枚举**（`BevAI_MODE_LVL1 = 0` 至 `BevAI_MODE_LVL5 = 4`），但全程序集仅有 **2 处**调用 `AIBattleSetting.SetBevAI_LVL`：选人界面 `PVPHeroSelectCtrl::CheckStart`（`L903119`）与官服 PVP 断线托管 `PVPMobaBattle::TuoguanOffLineOtherPlayer`（`L1413057`，显式传入 `1 = BevAI_MODE_LVL2`）。
   - **单机离线排位赛（`GodxRankedLocal`）与娱乐模式（`GodxModesLocal`）存在难度误降级 Bug**：`Open()` 先临时置 `gameType = 2` 隐藏了选人界面的「普通 / 困难」单选框，随后 `PVPHeroSelectCtrl::CheckStart` 仍读取预制体默认勾选的 `ToggleNormal.value == true` 并执行 `SetBevAI_LVL(0)`，最后 `StartBattle()` 又将 `gameType` 改回 `0 (PVCMoba)`。导致**离线排位赛 100% 被迫运行在入门档 `LVL1 (0)`**！
   - **单机人机 1v1/3v3/5v5 默认也是入门档 `LVL1 (0)`**：`AIBattleSetting.m_sBevAI_LVL` 冷启动静态默认值为 `0`，每次启动游戏进入人机选人，`singleInit`（`L897008`）默认勾选「普通 (`LVL1 = 0`)」。
   - **异地联机 1v1/3v3/5v5 硬编码为入门档 `LVL1 (0)`**：`WemobaLanSession.HandleMatchInit`（第 `1010` 行）显式调用了 `AIBattleSetting.SetBevAI_LVL(0)`。
   - 在 `LVL1 (0)` 下，AI 被施加三重硬性降智与经济阉割：
     1. **技能与大招乱砸小兵**：`BevHeroCondSkill`（`L1236470`）与 `BevHeroCondAutoMovingSkill`（`L1236313`）在 `gameType == 0 && GetBevAI_LVL() == 0` 时放行对小兵/野怪放主动技能与大招；只要 `GetBevAI_LVL() != 0`，AI **严格把主动技能与大招留给敌方英雄（`target.ActorType == 0`）**。
     2. **70% 金币收益阉割**：`BattlePvcMobaRecordSystem::InitModifyAttribute`（`L1332599`）在 `LVL1 (0)` 下把敌方队伍的 `ActorInfo.AILVLRatio` 设为 `7000`，`ActorInfo::get_Money`（`L289309`）将一切金币收入乘以 `0.70x`，导致敌方 AI 中后期永远买不起核心大件。
     3. **对线挨打不还手/不呼救**：`BattleHero::OnBehit`（`L1269423`）在 `LVL1 (0)` 下屏蔽小兵仇恨联动，且敌方加载弱化版战术表 `AIConfigDesc #22`（而非困难版 `#24`）。

2. **隐藏的“无属性作弊纯高智商档位” `BevAI_MODE_LVL3 (2)`**：
   - 核查全量 IL 分支证明：所有高智商行为开关（技能留给英雄、受击 3000ms 集火呼救、100% 正常金币 `AILVLRatio = 10000`、正常复活时长、困难战术表 `AIConfigDesc #24`）判断条件均为 `GetBevAI_LVL() != 0`（或 `!= LVL1`）。
   - 唯独给敌方 AI 额外加三维属性的 `BattleHero::ApplyEnemyDifficultyStats`（`L1269787`）写的是 `if ((uint)lvl > 1u) return;`（仅 `lvl == 0` 加 `+5%`、`lvl == 1` 加 `+10%` 生命/物攻/法强）。
   - 因此：**`BevAI_MODE_LVL2 (1)` 是带 +10% 属性加成的官方困难 AI**（适合单机追求高压挑战），而 **`BevAI_MODE_LVL3 (2)` 是原版内置的“100% 满血高智商 + 0% 属性作弊”纯公平困难 AI**（天然最适合离线排位公平竞技与异地联机）。

3. **重大额外发现：现行联机 `SetBevAI_LVL(0)` 潜藏高危“红蓝视角非对称金币/属性 Desync 炸弹”！**
   - 异地联机复用了 `MobaGameType.gameType == 0 (PVCMoba)`，且红方手机与蓝方手机各自的 `CoreEntry.gameContext.battleTeamType` 不同（蓝方为 `1`，红方为 `2`）。
   - 现行 `SetBevAI_LVL(0)` 触发 `BattlePvcMobaRecordSystem::InitModifyAttribute` 按本机视角 `battleTeamType` 给“非本机阵营的所有英雄（含真人与 AI）”写入 `AILVLRatio = 7000`（70% 金币）、缩放复活时间，并通过 `AIBattleConfig::GetAIMode` 按 `IsPlayerTeam` 分别赋予友方 `#23`、敌方 `#22` 的 `0x44/0x45` 攻防倍率！导致**蓝方手机算出的红方金币只有 70%，红方手机算出的红方金币却是 100%**，一旦触发 `AIPVPArm` 自动买装或商店买装即会引发双端经济与战斗数值分裂。
   - 同时本次审计还揪出另外 **2 处本机托管（`托管:开`）视角依赖分支**（`ActorAIVisual::GetAIVisualSeekMode` 读取本机 UI 索敌偏好、`ActorAISkillSelect::SelectSkill` 读取本机 `IsAIAutoUseBigSkillToggle` 大招开关）。下文给出的最小增强方案将**一次性在提升 AI 智商的同时彻底根除这 3 处联机潜在失步源**。

## 二、官方 AI 架构与全模式难度分配实证

### 2.1 `Moba.BevAI_LVL` 五档枚举与实际生效矩阵

定义位于 `Moba.BevAI_LVL`（`v55_ac.il:L1214895`）及 `Moba.AIBattleSetting`（`L1215309–L1215523`）：

| 枚举名 | 数值 | 选人 UI 对应 | 技能只打英雄 (`BevHeroCondSkill`) | 受击呼救 (`BattleHero::OnBehit`) | 敌方金币倍率 (`AILVLRatio`) | 敌方 `AIConfigDesc` (`GetAIMode`) | 敌方三维加成 (`ApplyEnemyDifficultyStats`) | 适用定位 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| `BevAI_MODE_LVL1` | `0` | 普通（默认） | 否（乱砸小兵） | 弱（忽略小兵线） | `7000` (`70%`) | `#22`（弱化档） | `+5%` (`500/10000`) | 新手教学/割草 |
| `BevAI_MODE_LVL2` | `1` | 困难 | **是（严留英雄）** | **完整开启** | `10000` (`100%`) | `#24`（困难档） | `+10%` (`1000/10000`) | 单机高压困难人机 |
| `BevAI_MODE_LVL3` | `2` | 未暴露 | **是（严留英雄）** | **完整开启** | `10000` (`100%`) | `#24`（困难档） | **`0%`（完全公平）** | **公平竞技/联机最佳档** |
| `BevAI_MODE_LVL4` | `3` | 未暴露 | 是 | 完整开启 | `10000` (`100%`) | `#24` | `0%` | 与 `LVL3` 等价 |
| `BevAI_MODE_LVL5` | `4` | 未暴露 | 是 | 完整开启 | `10000` (`100%`) | `#24` | `0%` | 与 `LVL3` 等价 |

### 2.2 行为树 XML 路由表（`AIBattleSetting::Get*AIID`）

`AISystem::CreateAIByID(int aiID)`（`L1218332`）通过 `AISystem.GetFilePath(aiID)` 加载对应行为树配置，各模式分配逻辑如下：

| 方法 / 调用入口 | IL 行号 | 普通英雄 `AIID` | 英雄 `55 (0x37)` 专属 `AIID` | 适用模式与单位 |
| :--- | :---: | :---: | :---: | :--- |
| `AIBattleSetting::GetPvpMobaHeroAIID` | `L1215376` | `1000` | `1011` | 标准 1v1 / 3v3 / 5v5 MOBA 英雄（单机人机、离线排位、异地联机） |
| `AIBattleSetting::GetPvpJJCHeroAIID` | `L1215402` | `1020` | `1021` | 异步竞技场（`ArenaBattleCreator::GetHeroAIID`, `L1297272`） |
| `AIBattleSetting::GetPvpRandomMobaAIID` | `L1215419` | `1030` | `1031` | 大乱斗 `IsRANDOMPVP()`（`BattleCreator`/`PVCSpawnMgr::GetHeroAIID`） |
| `AIBattleSetting::GetPvpMobaClonerAIID` | `L1215393` | `1010` | `1010` | 英雄分身/召唤镜像 |
| `AIBattleSetting::GetPveSingleHeroAIID` | `L1215436` | `2000` | `2001` | 闯关 PVE 副本地图英雄 |
| `AIBattleSetting::GetPveHdHeroAIID` | `L1215453` | `2100` | `2101` | 活动 PVE 副本地图英雄 |
| `AIBattleSetting::GetPvpMobaDogfaceAIID` | `L1215470` | `3000` | `3000` | 线上小兵 |
| `AIBattleSetting::GetPvpMobaTowerAIID` | `L1215479` | `3001` | `3001` | 防御塔 / 泉水 |

### 2.3 现行各模式 AI 难度逐一核查清单

1. **单机人机 1v1 / 3v3 / 5v5（大小地图）**：
   - `PVPHeroSelectCtrl::singleInit`（`L897008`）按 `AIBattleSetting.GetBevAI_LVL() == 0` 初始化 `ToggleNormal`（普通）和 `ToggleDiffic`（困难）。因冷启动 `m_sBevAI_LVL == 0`，默认必为 `LVL1 (0)`；仅玩家手动点选「困难」才在 `CheckStart`（`L903119`）设为 `LVL2 (1)`。
2. **离线排位赛（`GodxRankedLocal`，`L1750827–L1751040`）**：
   - `GodxRankedLocal::Open()` 先设 `MobaGameType.gameType = GameType.PVPMoba (2)`，导致 `PVPHeroSelectCtrl` 隐藏 `ToggleNormal` / `ToggleDiffic`；但点击开战时 `PVPHeroSelectCtrl::CheckStart` 无条件执行 `SetBevAI_LVL(ToggleNormal.value ? 0 : 1)`（预制体 `ToggleNormal.value` 默认 `true` -> 写入 `0`），紧接着 `GodxRankedLocal::StartBattle()` 将 `gameType` 切回 `0 (PVCMoba)`。**实锤 Bug：排位赛全程跑在最弱 `LVL1 (0)`**。
3. **离线娱乐模式（`GodxModesLocal`：大乱斗 / 克隆 / 无限火力）**：
   - 与排位赛同理，经 `PVPHeroSelectCtrl` 开局时若未改过难度按钮，同样落入 `LVL1 (0)`（其中大乱斗行为树走 `1030/1031`）。
4. **异步竞技场（`LocalArena18` / `GodxModesLocal::ArenaTeam` -> `ArenaBattleCreator`）**：
   - 全自动 3v3 战斗，使用 `AIID = 1020/1021`，`gameType != 0`，因此 `BevHeroCondSkill` 不触发 `gameType == 0 && LVL == 0` 的砸兵降智逻辑，双方英雄默认全力互甩技能。
5. **异地联机 1v1 / 3v3 / 5v5（`WemobaLanSession.HandleMatchInit:1010`）**：
   - 硬编码 `AIBattleSetting.SetBevAI_LVL(0)`，不仅令补位 AI 处于最弱 `LVL1 (0)`，还触发了 `BattlePvcMobaRecordSystem` 的视角非对称 `AILVLRatio = 7000` 隐患。

## 三、AI 思考频率、连招、索敌、回城、团战与自动出装机制深查

### 3.1 思考频率（`Moba.AISystem::OnFixedUpdate`，`L1218698–L1218735`）
- **实证结论**：在 `AISystem::OnFixedUpdate` 中：
  - `if (this.m_Owner.ActorType != 0)`（小兵、野怪、防御塔等非英雄单位）才会检查 `(Battle.AccuTime - m_PrevTickTime) >= 200`（每 `200ms` = 3 逻辑帧思考一次）。
  - **所有英雄（`ActorType == 0`）直接跳过 200ms 节流，每 1 逻辑帧（`66.6ms`，15Hz 满频）执行一次完整感知与行为树 Tick**，且完全基于确定性逻辑时钟 `Battle.AccuTime`，**不存在思考帧延迟瓶颈，无需也不能改用真实时间**。

### 3.2 技能与大招选择（`ActorAISkillSelect::SelectSkill` & `BevHeroCondSkill`）
- `BevHeroCondSkill::ExternalCondition`（`L1236416`）与 `BevHeroCondAutoMovingSkill::ExternalCondition`（`L1236260`）：
  - 当 `BevAI_LVL >= 1` 时，强制校验 `target.ActorType == 0`（仅对敌方英雄释放技能与移动施法连招），彻底杜绝把关键控制和大招交在兵线上导致团战空技能。
- `ActorAISkillSelect::SelectSkill`（`L1221137–L1221305`）：
  - 遍历英雄可用主动技能槽，过滤回城/恢复类特殊 `TargetType (3, 5)` 后检查 `IsSkillAvaliable_`（冷却、蓝量、施法距离）。
  - **注意第 `L1221251–L1221282` 行**：若 `IsPVEMode()` 且 `GetControlPlayer().IsPlayerActor(m_Owner)` 且 `SystemSetingsData.IsAIAutoUseBigSkillToggle == true`，当选中大招 `ActorAIUtils.IsUniqueSkill(skill)` 时会直接 `br IL_01a5` 跳过大招！这是给单机玩家挂机省大招的本地开关，但在联机托管下属于**本机设置污染逻辑层的失步隐患**。

### 3.3 视觉索敌优先级（`ActorAIHeroVisual` & `ActorAIVisual`，`L1249183` / `L1251147`）
- `ActorAIVisual::GetAIVisualSeekMode()`（`L1251147–L1251190`）：
  - 所有非本机主控 AI 默认恒返回 `0 (BEV_VISSEEKTARGET_NEARST)`，走 `CheckDistanceActorVisual`：**无脑打视野内距离最近的目标**（导致团战 AI 只打顶在前面的满血肉盾/小兵，残血脆皮在旁边输出也不切）。
  - 原版其实已经完整写好了按最低当前生命值索敌的 `CheckHpActorVisual`（`L1251851–L1251955`，枚举值 `BEV_VISSEEKTARGET_HP = 1`）：在 `m_VisualRange` 视野半径（定点数 `LogicVector3.CompareLen`）内筛选有效敌方目标，读取 `ActorAttribute.GetAttrValue(AttrType.HP = 1)` 锁定当前血量最低者！
  - 更关键的是：`ActorAIHeroVisual::UpdateVision` 内部按敌方英雄列表 -> 小兵列表 -> 建筑列表的顺序检索；若对英雄索敌启用 `BEV_VISSEEKTARGET_HP (1)`，**AI 会在攻击范围内自动集火秒杀残血敌方英雄**，且全程仅用 `LogicVector3` 整数定点数与逻辑属性 `AttrType 1`，**100% 确定性**！

### 3.4 战术参数表（`Moba.AIBattleConfig`，`L1214910–L1215308`）
`AIBattleConfig` 持有一组决定 AI 进退节奏的核心定点数参数（由 `AIConfigDesc` 表覆盖，默认兜底值如下）：
- `AI_TP_HPPRECENT_MIN`（默认 `3000` = **30% 血量**）与 `AI_TP_HPVAL_MIN`（默认 `200`）：`BevHeroCondTp`（`L1236070`）残血回城阈值。
- `AI_LINE_ESCAPE_HP_VAL`（默认 `1500` = **15% 血量**）：对线残血撤退阈值；此外 `BevHeroCondEscape`（`L1236208`）内置 `ActorAIUtils.CheckUnderTowerEscape`，无兵抗塔或被塔锁定时立即撤出塔外。
- `AI_GRINDBLOOD_MP_MIN`（默认 `7000` = **70% 蓝量**）：`BevHeroCondGrindBlood`（`L1237524`）对线消耗换血最低蓝量门槛——默认 70% 偏保守（蓝量低于 70% 就停止主动换血消耗），确定性下调至 `3500~4000`（35%~40% 蓝量）可显著提升对线压制力与连招积极性。
- `AI_GANK_DURA`（默认 `4000` = 4 秒）与 `AI_GANK_RADIUS`（默认 `400000`）：`BevHeroCondGank`（`L1237612`）游走支援持续时长与半径；配合 `BattleAIGankGroupSystem`（`L1241871`，每 `1000ms` 逻辑时间扫描抱团推塔/Gank 编组）。
- 静态模式映射数组（`<PrivateImplementationDetails>` 实测解包）：
  - `m_MyAiMode`：`[23, 6, 9, 12, 15, 23, 23, 23, 3]`
  - `m_FriendAiMode`：`[23, 5, 8, 11, 14, 23, 23, 23, 2]`
  - `m_EnemyAiMode`：`[23, 4, 7, 10, 13, 22, 24, 23, 1]`
  - 其中索引 `5` 为 `PVC_AI_LV1`（友方 `#23` vs 敌方弱化 `#22`），索引 `6` 为 `PVC_AI_LV2`（友方 `#23` vs 敌方困难 `#24`）。**友方 AI 在原版哪怕选了困难也一直拿 `#23` 而不是 `#24`**，若将友方与敌方统一升级为 `#24`，己方电脑队友也不会比对面蠢！

### 3.5 AI 自动出装系统（`Moba.AIPVPArm`，`L1682957–L1683380`）
- 在 `gameType == 0 (PVCMoba)` 下，`AIPVPArm::Init`（`L1683058`）直接订阅英雄逻辑层的 `ActorInfo.moneyChanged` 委托；每当逻辑帧结算加钱，立即同步调用 `ArmRecommendRule.UpdateQuickItems()` 按推荐出装表自动买装。
- 现有 `WemobaPatcher` 的 `H-10 (FilterEquipArmAI)` 已正确过滤掉所有真人槽位，仅保留纯 AI 槽位的 `AIPVPArm`。只要消除上文 `AILVLRatio = 7000` 的视角非对称金币缩放，双端 AI 的 `moneyChanged` 触发帧与购买装备 ID **100% 字节级一致**。

## 四、异地联机确定性安全核查（3 处视角/本地设置陷阱全清零）

在异地联机帧同步（Lockstep）下，蓝方客户端与红方客户端必须对场上全部 10 名英雄（含补位 AI 及开启托管的真人）跑出完全相同的逻辑指令流。经逐指令审计，共存在且仅存在以下 **3 处视角/本地配置耦合点**：

| 编号 | 风险位置（类::方法 + IL 偏移） | 失步触发机理 | 100% 确定性根治措施 |
| :---: | :--- | :--- | :--- |
| **D-1** | `BattlePvcMobaRecordSystem::InitModifyAttribute` (`L1332538–L1332656`) + `AIBattleConfig::GetAIMode` (`L1215114`) | 1) `LVL1 (0)` 下按 `actor.Team.m_TeamType != gameContext.battleTeamType` 给非本机阵营设 `AILVLRatio=7000` 与 `recoverTimeRatio`；<br>2) `GetAIMode` 按 `IsPlayer` / `IsPlayerTeam` 返回不同表项（`23` vs `22`/`24`），并把表里的 `HeroAIAttackRatio` / `HeroAIDefRatio` 写入战斗属性 `0x44` / `0x45`。红蓝两端 `battleTeamType` 相反导致双端金币与攻防倍率镜像分裂！ | 1) 联机统一设 `SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL3)`（跳过 `LVL1` 非对称 70% 金币惩罚，且不触发属性作弊）；<br>2) Hook `AIBattleConfig::GetAIMode`：联机模式下忽略 `IsPlayer`/`IsPlayerTeam`，**全员对称返回 `24`**；同时在 `InitModifyAttribute` 联机模式下将全员 `0x44`/`0x45` 攻防修正锁定为 `10000`（1.0x）。 |
| **D-2** | `ActorAIVisual::GetAIVisualSeekMode` (`L1251147`, `IL_0000..IL_0037`) | 当 `GetControlPlayer().GetControlledActor() == m_Owner`（本机玩家点“托管”）时读取本机 `AIBattleSetting.GetAIVisualSeekMode()`，而远端客户端对该英雄判为非本机玩家直接返回 `0`。若本机设了“优先血量最少”，托管瞬间双端索敌目标分叉！ | Hook `ActorAIVisual::GetAIVisualSeekMode`：对所有英雄 AI（单机+联机、电脑+托管）**统一恒定返回 `BEV_VISSEEKTARGET_HP (1)`**，既消灭双端托管分叉，又让全体 AI 学会集火残血！ |
| **D-3** | `ActorAISkillSelect::SelectSkill` (`L1221251`, `IL_0112..IL_0167`) | 当 `IsPVEMode()` 且 `GetControlPlayer().IsPlayerActor(m_Owner)` 时读取本机 `SystemSetingsData.IsAIAutoUseBigSkillToggle` 决定托管是否跳过大招，远端则正常放大招。 | Hook `SystemSetingsData::get_IsAIAutoUseBigSkillToggle`：在 `WemobaLanSession.IsOnlineGame` 为真时恒返回 `false`（联机托管双端统一允许释放大招）。 |

## 五、最稳妥高收益的 3 条最小确定性智能增强方案（附精确注入代码）

以下 3 条方案全部只改逻辑层纯整数/枚举返回，**零 `Time.realtimeSinceStartup`、零非确定性随机、零 `.bytes` 资源改动、零 UI 侵入**，单机体验立竿见影，联机双端 100% 字节级一致。

### 方案 1：全模式解锁官方最高智商 AI + 根除联机 `BattlePvcMobaRecordSystem` 红蓝经济/属性失步（必做，收益最高）

- **设计策略**：
  1. **单机人机选人（`PVPHeroSelectCtrl::singleInit`）**：冷启动将 `AIBattleSetting` 默认难度从 `LVL1 (0)` 提升为 `LVL2 (1, 困难)`，选人界面默认高亮「困难」，但**完整保留玩家手动切回「普通」的自由**。
  2. **离线排位赛 & 娱乐模式（`GodxRankedLocal` / `GodxModesLocal`）**：修复 `CheckStart` 隐藏按钮误写 `LVL1 (0)` 的 Bug——当选人界面难度单选框被隐藏（`!ToggleNormal.gameObject.activeInHierarchy`）时，强制使用 **`BevAI_MODE_LVL3 (2)`（满智商 + 100% 金币 + 0% 属性作弊，绝对公平排位）**（若希望离线排位敌方也带 +10% 属性压迫感则传 `BevAI_MODE_LVL2 (1)`）。
  3. **异地联机（`WemobaLanSession.HandleMatchInit` + `AIBattleConfig::GetAIMode` + `InitModifyAttribute`）**：
     - 将 `WemobaLanSession.cs:1010` 的 `AIBattleSetting.SetBevAI_LVL(0)` 改为 `AIBattleSetting.SetBevAI_LVL((BevAI_LVL)2)`（`BevAI_MODE_LVL3`）；
     - 拦截 `AIBattleConfig::GetAIMode(BattleActor, AIMode)`：在联机模式下无视 `IsPlayerTeam` **恒返回 `24`**（红蓝双方所有 AI 对称启用最高档 `#24` 困难战术配置）；单机困难（`LVL >= 1`）下也将友方 AI 从 `#23` 同步提至 `#24`，消除“队友比对手蠢”的痛点；
     - 在 `BattlePvcMobaRecordSystem::InitModifyAttribute` 末尾（联机模式下）强制将 `actor.actorInfo.AILVLRatio = 10000` 且将属性 `0x44` / `0x45` 归零为无偏置（或令 `AIBattleConfig::GetHeroAIAttackRatio` / `GetHeroAIDefRatio` 在联机下恒返回 `10000`），从根源上保证红蓝双端战斗属性与金币 100% 对称。

- **精确目标方法签名**：
  - `Moba.AIBattleSetting::m_sBevAI_LVL`（静态字段初值改为 `BevAI_MODE_LVL2 = 1`，或 `EnsureBootstrap` 初始化时调用 `AIBattleSetting.SetBevAI_LVL((BevAI_LVL)1)`）
  - `PVPHeroSelectCtrl::CheckStart(UnityEngine.GameObject)`（`v55_ac.il:L903110`）
  - `Moba.AIBattleConfig::GetAIMode(Moba.BattleActor, Moba.AIMode)`（`v55_ac.il:L1215114`）
  - `Moba.AIBattleConfig::GetHeroAIAttackRatio()` / `GetHeroAIDefRatio()`（`v55_ac.il:L1215268` / `L1215282`）

- **`LanHooks.cs` / `WemobaLanSession.cs` 最小参考实现**：
```csharp
// 1. WemobaLanSession.cs -> HandleMatchInit (替换原第 1010 行 SetBevAI_LVL(0)):
AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL3); // 2: 满智商(技能只打英雄+100%经济) + 0%属性作弊

// 2. LanHooks.cs -> EnsureBootstrap() 冷启动初始化一次:
AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL2); // 单机默认选中“困难”，玩家仍可在UI切回“普通”

// 3. LanHooks.cs -> 修复排位/娱乐模式隐藏 Toggle 时误回退 LVL1 的 Bug (在 PVPHeroSelectCtrl::CheckStart 返回后修正):
public static void FixHiddenToggleAiDifficulty(PVPHeroSelectCtrl ctrl)
{
    if (WemobaLanSession.IsOnlineGame)
    {
        AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL3);
        return;
    }
    if (ctrl != null && ctrl.ToggleNormal != null && !ctrl.ToggleNormal.gameObject.activeInHierarchy)
    {
        // 离线排位赛 / 娱乐模式：隐藏了难度开关，启用公平满智商困难 AI (LVL3 = 2)
        AIBattleSetting.SetBevAI_LVL(BevAI_LVL.BevAI_MODE_LVL3);
    }
}

// 4. LanHooks.cs -> 对称化 AIBattleConfig::GetAIMode (消除联机 IsPlayerTeam 视角分叉 + 升级队友智商):
public static int OverrideGetAIMode(Moba.BattleActor actor, int mode)
{
    if (WemobaLanSession.IsOnlineGame)
    {
        return 24; // 联机红蓝全员 100% 对称使用官方最高档困难战术表 #24
    }
    if ((mode == 6 || AIBattleSetting.GetBevAI_LVL() != BevAI_LVL.BevAI_MODE_LVL1) && !Moba.BattleUitls.IsPlayer(actor))
    {
        return 24; // 单机困难/排位下，己方 AI 队友同样使用 #24 困难参数，不再弱于敌方
    }
    return -1; // < 0 走原函数默认逻辑（保留单机“普通”档原汁原味）
}

// 5. LanHooks.cs -> 联机对称锁定 AI 攻防修正倍率为 10000 (1.0x):
public static int OverrideOnlineAiStatRatio(int origRatio)
{
    return WemobaLanSession.IsOnlineGame ? 10000 : origRatio;
}
```

### 方案 2：全局确定性“智能残血集火索敌” + 根除联机托管索敌与大招开关失步（极高实战体感收益）

- **设计策略**：
  1. 在 `Moba.ActorAIVisual::GetAIVisualSeekMode()`（`L1251147`）中：只要当前非单机普通档（即 `WemobaLanSession.IsOnlineGame || AIBattleSetting.GetBevAI_LVL() != BevAI_LVL.BevAI_MODE_LVL1`），对所有非本机手操状态下的 AI（含电脑英雄与托管状态英雄）**统一确定性返回 `1`（`BEV_VISSEEKTARGET_HP`）**。
     - 实战效果：AI 在视野与施法范围内不再傻打顶在最前面的满血坦克，而是**自动优先锁定并集火血量最低的残血敌方英雄完成收割**！
     - 联机安全：彻底绕开了原函数 `IL_0000..IL_0037` 对 `GetControlPlayer()` 与本机 UI 索敌设置的读取，红蓝双端对所有电脑与托管英雄恒走 `CheckHpActorVisual`（纯定点数坐标 `LogicVector3` + 逻辑血量 `AttrType 1`），**零失步风险**。
  2. 在 `SystemSetingsData::get_IsAIAutoUseBigSkillToggle()` 中：当 `WemobaLanSession.IsOnlineGame` 为真时恒返回 `false`，封死 `ActorAISkillSelect::SelectSkill`（`L1221261`）中因玩家本机设置“托管不用大招”导致的联机托管技能分叉。

- **精确目标方法签名**：
  - `Moba.ActorAIVisual::GetAIVisualSeekMode()`（`v55_ac.il:L1251147`，返回 `Moba.BEV_VISSEEKTARGET_MODE` / `int32`）
  - `SystemSetingsData::get_IsAIAutoUseBigSkillToggle()`（返回 `bool`）

- **`LanHooks.cs` 最小参考实现**：
```csharp
// Hook Moba.ActorAIVisual::GetAIVisualSeekMode()
public static int OverrideAIVisualSeekMode(Moba.ActorAIVisual self)
{
    if (WemobaLanSession.IsOnlineGame)
    {
        return 1; // BEV_VISSEEKTARGET_HP: 联机双端 100% 确定性统一优先集火残血目标
    }
    if (AIBattleSetting.GetBevAI_LVL() != BevAI_LVL.BevAI_MODE_LVL1)
    {
        return 1; // 单机困难 / 离线排位：AI 自动集火残血收割
    }
    return -1; // 单机普通档走原逻辑
}

// Hook SystemSetingsData::get_IsAIAutoUseBigSkillToggle()
public static int OverrideOnlineAutoBigSkillToggle()
{
    // 返回 0 (false) 强制联机托管允许放大招，消除本机设置差异；返回 -1 走单机原设置
    return WemobaLanSession.IsOnlineGame ? 0 : -1;
}
```

### 方案 3：确定性战术激进度微调（降低换血蓝量门槛 + 延长游走支援窗口，告别对线发呆与半路折返）

- **设计策略**：
  原版 `AIBattleConfig`（`L1214930–L1215265`）中有两个参数过于保守，导致 AI 经常在线上“干瞪眼普攻不放技能消耗”或“去支援走到一半时间到了立刻回头”：
  1. `Get_AIGrindBloodMpMin()`（`L1215238`，默认 `7000` = 70% 蓝量）：`BevHeroCondGrindBlood`（`L1237524`）要求当前蓝量百分比 `>= AI_GRINDBLOOD_MP_MIN` 才允许主动上前用技能消耗敌方英雄！一旦放了两三个技能蓝量降到 69%，AI 就停止消耗发呆。在困难/联机档将其确定性下调至 **`3500`（35% 蓝量）**，AI 在对线期压制力与连招频率立刻大幅提升，同时仍保留 35% 蓝量用于逃生或团战大招。
  2. `Get_AIGankDura()`（`L1215182`，默认 `4000` = 4000ms）：`BevHeroCondGank`（`L1237612`）限制每次触发 Gank 支援仅持续 `4 秒`（`Battle.AccuTime - gankParam.startTime > Get_AIGankDura()` 即强行调用 `SetGankFinished()` 中止支援折返），在大地图 5v5 中 4 秒根本走不到河道中路就会鬼畜折返。在困难/联机档将其确定性提升至 **`9000`（9000ms = 9 秒）**，让 AI 游走包夹真正能打完一波支援团战。
  3. `Get_AITpHpPrecentMin()`（`L1215168`，默认 `3000` = 30% 血量）：已是较合理的残血回城线（若低于 25% 容易被一套带走，维持原表 `2500~3000` 即可，无需激进改动以免送人头）。

- **确定性证明**：
  - `BevHeroCondGrindBlood` 仅用整数乘法 `(curMp * 10000 / maxMp) >= Get_AIGrindBloodMpMin()`；
  - `BevHeroCondGank` 仅用确定性逻辑帧累计毫秒 `OwnerBattle.AccuTime - gankParam.startTime <= Get_AIGankDura()`；
  - 两处均**不依赖任何本机视角、帧率或浮点数**，红蓝双端在相同逻辑帧得出 100% 相同的布尔结果。

- **`LanHooks.cs` 最小参考实现**：
```csharp
// InsertBeforeEveryRet on Moba.AIBattleConfig::Get_AIGrindBloodMpMin()
public static int TuneGrindBloodMpMin(int origVal)
{
    if (WemobaLanSession.IsOnlineGame || AIBattleSetting.GetBevAI_LVL() != BevAI_LVL.BevAI_MODE_LVL1)
    {
        return origVal > 3500 ? 3500 : origVal; // 35% 蓝量以上积极连招消耗（原版 70% 过早哑火）
    }
    return origVal;
}

// InsertBeforeEveryRet on Moba.AIBattleConfig::Get_AIGankDura()
public static int TuneGankDurationMs(int origVal)
{
    if (WemobaLanSession.IsOnlineGame || AIBattleSetting.GetBevAI_LVL() != BevAI_LVL.BevAI_MODE_LVL1)
    {
        return origVal < 9000 ? 9000 : origVal; // 9 秒完整支援窗口，解决 5v5 大地图 4 秒半路折返鬼畜
    }
    return origVal;
}
```

## 六、实施优先级与零风险核验清单

| 优先级 | 方案项 | 修改体量 | 单机体感提升 | 联机确定性收益 |
| :---: | :--- | :---: | :--- | :--- |
| **P0** | **方案 1**：默认困难档 + 排位修复 `LVL3` + 联机 `LVL3` & `GetAIMode=24` 对称化 | ~35 行 C# + 4 个 Cecil Hook | 彻底告别把大招砸小兵、70% 穷鬼 AI 与排位误降级，队友 AI 同步变聪明 | **直接修复现行 `LVL1` 红蓝视角非对称 70% 金币与攻防属性分裂隐患** |
| **P0** | **方案 2**：`GetAIVisualSeekMode -> 1 (HP)` + 联机屏蔽本机托管禁大招开关 | ~20 行 C# + 2 个 Cecil Hook | 团战自动锁定残血英雄收割，不再死磕满血前排 | **彻底消除玩家联机开启“托管”时的本机索敌偏好与大招设置失步** |
| **P1** | **方案 3**：`AIGrindBloodMpMin -> 3500` + `AIGankDura -> 9000` | ~16 行 C# + 2 个 Cecil Hook | 对线高频技能压制换血，5v5 大地图游走支援不再半路折返 | 纯 `Battle.AccuTime` 与整数属性比较，**100% 双端字节级一致** |
