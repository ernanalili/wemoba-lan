# 《全民超神》异地多人联机协议契约与客户端 Hook 架构规格书

- **基线包体**：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk`
- **反编译验证工具**：`/opt/homebrew/bin/monodis`（`Assembly-CSharp.dll` 共 1,773,911 行 IL / 5,280 个类型；`Assembly-CSharp-firstpass.dll` 共 966,245 行 IL / 1,624 个类型，零报错核验）
- **目标服务端**：腾讯云 `42.194.211.103`（第一阶段：1v1 / 3v3 / 5v5 建房开黑对战 + 人机补位；大厅/英雄/皮肤/宝石/养成保持现有离线逻辑）

---

## 1. 现有离线对战开局调用链（基于 V55 真实反编译）

在基线 APK 中，离线对战并非走原版联机 `PVPMobaCreator` + `NetBattleDriver`，而是由离线补丁类（`GodxBotRoster`、`GodxRankedLocal`、`GodxModesLocal`、`GodxVisuals`、`LoadingArtwork`、`VersusStones39`、`VersusStoneLevels40` 等）将对战引导至引擎内置的**本地完整推演管线（`Moba.PVCMobaCreator` + `Moba.PVCMobaBattle` + `Moba.LocalBattleDriver` + `Moba.PVCSpawnMgr`）**。完整调用链如下：

### 1.1 模式入口与房间静态上下文初始化（`PVPSystemCtrl` / `GodxRankedLocal` -> `BattleServerLogicCtrl`）

1. **常规 1v1 / 3v3 / 5v5 离线对战入口（`PVPSystemCtrl`）**：
   - `PVPSystemCtrl::OnShow(object param)` 绑定各对战按钮回调：
     - 1v1 人机对战：`pvpBtn_1`（原匹配）与 `pvEBtn_1` -> `PVPSystemCtrl::PVE1Fuc(GameObject)`
     - 3v3 人机对战：`pvEBtn_3` -> `PVPSystemCtrl::PVE3Fuc(GameObject)`
     - 5v5 小地图/大地图对战：`PvcBtn_5` -> `PVPSystemCtrl::PVE5Fuc(GameObject)`、`BigPvcBtn_5` -> `PVPSystemCtrl::BigPVE5Fuc(GameObject)`（以及克隆/无限火力等娱乐入口设置 `BattleServerLogicCtrl.matchType`）
   - 点击 `PVE1Fuc` / `PVE3Fuc` / `PVE5Fuc` / `BigPVE5Fuc` 时依次设置全局静态上下文：
     - `Moba.MobaGameType::set_mainLandType(MobaResDBMeta.MainlandPlayType)`（例如 1v1 为 `5`，3v3/5v5 对应各自 `MainlandPlayType`）
     - `Moba.MobaGameType::set_gameType(Moba.GameType)`：传入 `0`（即 `Moba.GameType.PVC`）
     - `BattleServerLogicCtrl::set_Default(false)`
     - `BattleServerLogicCtrl::iMapID`：写入对应地图 ID（1v1 为 `1`，3v3/5v5 为对应地图配置 ID）
     - `BattleServerLogicCtrl::myTeam = new int32[N]`、`BattleServerLogicCtrl::enemyTeam = new int32[N]`（`N` 为 `1` / `3` / `5`）
     - 初始化双方召唤师技能容器 `BattleServerLogicCtrl::stTeamASkill` 与 `stTeamBSkill`（类型 `MOBAProtocol.CSTeamRoleSkill`，将 `astRoleSkillList[0].ullRoleID` 设为 `Moba.RoleInfoCache.playerID`）
     - 调用 `UIEntryMgr.Instance.Entry(UIEntryFun.PVPHeroSelect, ...)` 打开选人界面 `PVPHeroSelectCtrl`。
2. **离线排位入口（`GodxRankedLocal`）**：
   - `QualifyingSystemCtrl::SingleMobaFuc` 调用 `GodxRankedLocal::Open(bool big)`，在本地伪造 `MOBAProtocol.CSMatchResultRes` 并调用 `BattleServerLogicCtrl::EnterDefaultRoom(CSMatchResultRes)` -> `BattleServerLogicCtrl::RealEnterDefaultRoom()` 进入选人。
3. **其余离线模式（`GodxModesLocal` / `LocalArena18`）**：
   - `GodxModesLocal` 专职接管**挑战模式**（`StartChallenge` / `NextChallenge` / `TickChallenge`）与**离线竞技场/角斗场**（`PrepareArena` / `EnterArena` / `CreateArenaTeam` / `TickArena`，配合 `LocalArena18::Lineup` / `Challenge`），通过 `GodxModesLocal::LocalNetwork()` 拦截 `NetSyncMessage` 中的地图加载与倒计时网络包。

### 1.2 选人、皮肤、人机补位与 `BattleCreationParams` 组装（`PVPHeroSelectCtrl::CheckStart`）

选人界面 `PVPHeroSelectCtrl` 在玩家选定英雄后，将玩家所选英雄 ID 放在 `BattleServerLogicCtrl.myTeam[0]`，其余友方槽位 `myTeam[1..N-1]` 与敌方槽位 `enemyTeam[0..N-1]` 填充人机英雄 ID。玩家点击开局按钮触发**已被离线补丁原地重写**的 `PVPHeroSelectCtrl::CheckStart(GameObject btn)`（IL 行 `902943-903233`）：

1. **特殊模式归一化**：若 `BattleServerLogicCtrl.matchType == 8`（克隆大作战），将 `myTeam[1..N-1]` 全部覆写为 `myTeam[0]`，`enemyTeam[1..N-1]` 全部覆写为 `enemyTeam[0]`。
2. **构造双方 `Moba.MBHeroData[]` 与 `MOBAProtocol.HeroDataCS`**：
   - 遍历 `BattleServerLogicCtrl.myTeam` 创建 `V_0 = new Moba.MBHeroData[N]`：
     - 每个槽位 `new MOBAProtocol.HeroDataCS()`，写入 `wID = (ushort)myTeam[i]`；
     - 当 `i == 0`（本地玩家）时，写入 `dwUsingSkin = this.heroModel.heroSkin`（玩家当前选中皮肤 ID）；当 `i > 0`（友方人机）时先填 `dwUsingSkin = 0`；
     - 调用 `Moba.MBHeroData::CreateHeroDataBySeverData(HeroDataCS)` 生成 `MBHeroData`。
   - 遍历 `BattleServerLogicCtrl.enemyTeam` 创建 `V_5 = new Moba.MBHeroData[N]`（`wID = (ushort)enemyTeam[j]`，`dwUsingSkin = 0`）。
3. **离线人机昵称、头像框与随机皮肤注入（`GodxBotRoster::Begin`）**：
   - 调用 `GodxBotRoster::Begin(MBHeroData[] blue, MBHeroData[] red)`：
     - 记录 `GodxBotRoster.LocalGemHero = blue[0].heroID`；
     - 使用 `UnityEngine.Random::Range(int32, int32)` 从内置名字池 `GodxBotRoster.pool` 洗牌生成全部人机昵称 `names[]`；
     - 对除 `blue[0]` 外的每个人机槽位调用 `GodxBotRoster::PickSkin(MBHeroData)`（内部读取 `HeroDescCompress.astSkinList` 并再次调用 `UnityEngine.Random::Range` 随机挑皮肤），写回 `hero.heroSeverData.dwUsingSkin` 及 `GodxBotRoster.skins[]`（供加载页 `PVCLoadingCtrl` / `PVCPlayerItem` 与结算页 `ResultData` 显示）。
4. **写入全局开局参数（`MAMI.GameContext::InitLocalTeam` & `InitMap`）**：
   - 调用 `MAMI.CoreEntry.gameContext.InitLocalTeam(MBHeroData[] myTeam, MBHeroData[] enemyTeam)`（IL 行 `441089-441545`）：
     - `GameContext.bcparams.randSeed = 0`
     - `MAMI_Logic.DecimalMath.iFramesPerSecond = 15`
     - `GameContext.bcparams.framePerSecond = 15`
     - 构造 `bcparams.blueTeamStateParams`（`teamType = BattleTeamType.BlueTeam (1)`，`heroCount = myTeam.Length`，`heros = new BattleHeroCreationParams[N]`，逐槽位拷贝 `roleId = heroID`、`skinId = heroSeverData.dwUsingSkin` 及默认 `LogicVector3 birthPos`）与 `bcparams.redTeamStateParams`（`teamType = BattleTeamType.RedTeam (0)`）。
   - 保存宝石方案：`stoneCtrl.SaveHeroUseShceme(heroModel.heroId)` -> `LoadingArtwork::FlushGemPreferences()`。
   - 设置地图：`MAMI.CoreEntry.gameContext.InitMap(BattleServerLogicCtrl.iMapID)` -> 写入 `bcparams.stageParams.stageID = mapId` 与 `stageName = LevelDataBase.GetMapFileName(mapId)`。
   - 设置 AI 难度：`Moba.AIBattleSetting::SetBevAI_LVL(ToggleNormal.value ? 0 : 1)`。
   - 通知排位状态：`GodxRankedLocal::StartBattle()`。
5. **切入战斗引导场景**：
   - 调用 `MAMI.CoreEntry.transActionMgr.ChangeScene((MAMI.SceneType)5, "MobaEntry", false, true, null, null, null)`。

### 1.3 战场创建、实体刷新与玩家/AI 绑定（`PvpBattleTest` -> `PVCMobaCreator` -> `PVCMobaBattle` / `PVCSpawnMgr`）

1. **`PvpBattleTest` 离线劫持点（IL 行 `1418795-1419180`）**：
   - Unity 场景 `"MobaEntry"` 内挂载的启动脚本为 `PvpBattleTest`。离线基线已将其篡改：
     - `.ctor()`：`new Moba.PVCMobaCreator()` 存入 `mBattleCreator`（字段声明类型仍为 `Moba.PVPMobaCreator`，运行时实例为 `PVCMobaCreator`）；
     - `Awake()`：调用 `InitializeBattleCreationParams()` 后强制 `Moba.MobaGameType::set_gameType(0)`（`GameType.PVC`）；
     - `Start()`：实例化 `this.mBattleDriver = new Moba.LocalBattleDriver()`，并调用 `mBattleCreator.BeginCreateBattle(...)`。
2. **`PVCMobaCreator` 与 `PVCMobaBattle` / `PVCSpawnMgr`**：
   - `Moba.PVCMobaCreator::BeginCreateBattle` 创建 `new Moba.PVCMobaBattle(bcparams, this)` 并调用 `Battle::OnInit()`：
     - 挂载全套本地子系统：`BattlePvcMobaResultEvaluator`、`BattlePvcMobaEquipSystem`、`BattlePvcMobaRecordSystem`、`BattlePvcMobaSkillPtSystem`、`BattlePvcMobaActorEventDispatch`、`BattlePvcMobaPropsSystem`、**`Moba.PVCSpawnMgr`**、`Moba.PvcDeadEventMgr`、`BattleAIGankGroupSystem`；
     - 调用 `BeginCreateBattleStage` -> `TransAction::ChangeScene` 加载真实地图场景（经 `GodxVisuals::HighScene(string)` 按高清开关映射场景名）。
   - 场景与预加载资源就绪后触发 `Moba.BattleCreator::OnBattleStageLoaded()`：
     - 创建 `RedTeam (0)`、`BlueTeam (1)`、`WhiteTeam (2)`（中立野怪阵营）；
     - 依次调用 `BattleCreator::CreateBattleTeam` -> `BattleCreator::CreateBattleHero`（内部通过 `BattleCreator::GenObjID(index, teamFlag)` 生成确定性对象 ID，读取 `BattleStage.blueBirthPos/redBirthPos` 出生点，调用 `BattleTeam::CreateHero` -> `BattleHero::Init`）：
       - **等级与基础属性**：从配置表初始化 1 级属性；在 `BattleHero::Init` 末尾调用离线补丁注入的 `Moba.BattleHero::ApplyEnemyDifficultyStats()`（对 `!BattleUitls.IsPlayerTeam(this)` 的敌方人机按普通/困难难度增加 5% 或 10% 最大生命、物攻、法强）；
       - **宝石属性**：`MAMI_Logic.ActorInfo::InitHeroDataStoneAttibute` 调用 `VersusStones39::SelectPage` 与 `VersusStones39::ReadScheme`（结合 `ActorInfo::ReadForLocalVersusGemGrowth`），将玩家宝石页或人机预设宝石写入 `ActorAttribute`。
     - `PVCSpawnMgr::FillSpawnGroupDesc()` 读取地图 `GroupSpawnDesc`（`astSpawnList` + `GroupDesc`），在战斗运行期 `PVCSpawnMgr::OnFixedUpdate()` 按逻辑帧累计时间 `Battle.AccuTime` 定时刷出防御塔、基地、双方兵线（`CreateDogface`）与野怪/大小龙（`CreateMonster` / `CreateBoss`）。
3. **受控玩家与 AI 绑定（`LocalBattleDriver::Start` & `PvcMobaPhase_Running`）**：
   - `Moba.LocalBattleDriver::Start()`（IL 行 `1356669`）默认取 `BlueTeam.Members[0]`：
     - 调用 `battle.PlayerManager.CreatePlayer(actor.ActorId, "Player1")` 创建 `Moba.BattlePlayer`；
     - `battlePlayer.AddBattleActor(actor.actorInfo.iRole, actor)`；
     - `PlayerManager.SetControlPlayerId(actor.ActorId)`、`PlayerManager.SetControlTeamType(BattleTeamType.BlueTeam)`；
     - `MAMI.CoreEntry.gameContext.OwnerPlayerObjID = actor.ActorId`；
     - `battle.GetBattleEquipSystem().InitPlayerArmShop(actor.actorInfo)`。
   - 进入 `Moba.PvcMobaPhase_Running` 后，非本地受控英雄均开启行为树 AI（`BattleActor::EnableAutoAI(true)`）及自动出装 AI（`AIPVPArm::Enable`）、自动加点 AI（`BattleSkillPtSystem::AIUseSkillPoint`）。

---

## 2. 原版联网与帧同步（Lockstep）架构深度剖析

经对 `Assembly-CSharp.dll` 与 `Assembly-CSharp-firstpass.dll` 全量交叉引用核验，《全民超神》客户端内部**同时留存了两代同步架构代码**。彻底厘清二者边界是本次联机架构设计最关键的前提。

### 2.1 双轨真相：原版公网 `BattleSVR` 权威状态同步 vs 引擎内置 15 FPS 锁步帧同步（Lockstep）

| 维度 | 轨道 A：原版公网联网轨（`PVPMobaBattle` + `NetBattleDriver`） | 轨道 B：引擎内置锁步/本地推演轨（`PVCMobaBattle` + `LocalBattleDriver`） |
| --- | --- | --- |
| 战场创建器 | `Moba.PVPMobaCreator`（继承 `Moba.NetBattleCreator`，构造时调用 `EnableServerAI()`） | `Moba.PVCMobaCreator`（继承 `Moba.BattleCreator`） |
| 战场实例 | `Moba.PVPMobaBattle`（**不含** `PVCSpawnMgr`） | `Moba.PVCMobaBattle`（**内置** `PVCSpawnMgr` 完整刷兵/刷野/刷塔） |
| 单位 AI 与伤害权威 | `PvpBattleTest::OnBattleCreated` 显式执行 `EnableAllDogfaceAI(false)`、`EnableAllTownAI(false)`、`EnableAllMonsterAI(false)`；刷怪、视野（`ENTER_VIEW=0x19`/`LEAVE_VIEW=0x21`）、伤害（`EFFECT_NOTIFY=0x14`）、属性（`ATTR_CHANGE_NOTIFY=0x1a`）全由腾讯闭源 C++ `battlesvr` 计算下发 | 客户端 100% 独立完成所有英雄、小兵、野怪、防御塔寻路、技能流（`SkillFlowMgr`）、暴击伤害（`DamageCalculator`）、装备与金钱结算 |
| 传输通道 | `Moba.Net.ConnObjectBase` 调用原生加密库 `Apollo.TGCPAPI`（TCONND）收发 `MOBAProtocol.CSBattlesvrReq/Res` | 零外部加密库依赖；`System.dll` 原生提供 `System.Net.Sockets.Socket` |
| 帧同步协议现状 | `CS_SUB_MSGID_BATTLESVR_SYNC_FRAME = 6` 在整个 `Assembly-CSharp.dll` 中**无任何引用**（早期废弃枚举） | **`Moba.BattleInputCollection` + `Moba.NetSyncCode` + `Moba.comm_sync_struct` + `Moba.BattleInputHander` 完整可用且正在驱动每帧战斗！** |

> **架构铁律**：我们没有腾讯闭源 C++ `battlesvr` 服务端（在服务端重写 453 张 `MobaResDBMeta` 表、RPN 公式引擎、`SkillFlowMgr` 技能节点图与 NavMesh 寻路既不现实也违背最小侵入原则）。因此，异地多人联机**严禁切回 `PVPMobaBattle` / `NetBattleCreator`**，而必须**复用 `PVCMobaBattle` + `PVCSpawnMgr` 完整推演内核，将 `LocalBattleDriver` 替换为网络锁步驱动（Lockstep Relay）**！

### 2.2 引擎内置帧同步（Lockstep）核心机制核验

#### （1）固定逻辑步长与帧号推进（`Moba.LocalBattleDriver::UpdateLogic`）
- **逻辑帧率**：`MAMI_Logic.DecimalMath.iFramesPerSecond = 15`（`bcparams.framePerSecond = 15`，即 15 FPS 逻辑帧，约 `66.67ms/帧`）。
- **零浮点累积误差的时间步长公式**（`LocalBattleDriver::UpdateLogic`，IL 行 `1356488-1356509`）：
  引擎以 `0.1ms`（万分之一秒）为整数时间单位计算第 `F-1` 帧到第 `F` 帧的精确间隔 `lCurrFrameInterval`：
  $$\text{prevTime}_{0.1\text{ms}} = \lfloor \frac{(F - \Delta F) \times 10000}{15} \rfloor, \quad \text{currTime}_{0.1\text{ms}} = \lfloor \frac{F \times 10000}{15} \rfloor, \quad \text{lCurrFrameInterval} = \text{currTime}_{0.1\text{ms}} - \text{prevTime}_{0.1\text{ms}}$$
  当每次固定单步推进 $\Delta F = 1$（`dtFrame = 1`）时，`lCurrFrameInterval` 严格按 **`666, 667, 667`（单位 `0.1ms`）** 循环，每 15 帧之和恒等于 `10000`（`1000.0ms`），跨平台 100% 整数确定！
- **离线本地「回帧」模拟位置**：
  离线版正是通过 `PvpBattleTest::Start()` 实例化 `Moba.LocalBattleDriver`（配合 `GodxModesLocal::LocalNetwork()` 短路 `NetSyncMessage::BattleSVRFinishLoadMap` / `BattleSVRCountDownFinish` / `BattleSVRRTTRequest`，以及 `BattleUitls::IsOnlineBattle()` / `BattleDriver::IsSkillUseNet()` 返回 `false`），在本地 `OnUpdate()` 中累加 `fCurrElaspedTime += Time.deltaTime`，并在 `OnFixedUpdate()` -> `LocalBattleDriver::UpdateLogic()` 中直接把当前收集的 `mCurrentInputCollection` 拷贝进 `mLastInputCollection` 立即调用 `DoLogicFrame` 完成本地自产自消「回帧」。

#### （2）本地操作采集全入口核验
客户端在渲染帧（`Update`）采集玩家操作时，分为**已进入 `CurrentInputCollection` 的主通道操作**与**PVC 模式下直写本地状态的旁路操作**两类：

1. **主通道操作（原生写入 `BattleDriver.Instance.CurrentInputCollection`）**：
   所有核心操控组件通过 `Mediator` 对象池分配 `Moba.BattleInput` 与 `Moba.BattleInputArgs` 子类，调用 `BattleInput::Init(int32 _cmdId, int32 _frame, int32 _playerID, BattleInputArgs _args)` 后追加至 `BattleDriver.Instance.CurrentInputCollection`：
   - **摇杆/点击移动**（`EasyJoyStickEx`、`LongPressHandler`、`SimpleTapRecognizer`）：
     - `BattleInputCmd_MoveStart (1)` -> `Moba.BattleInputArgs_MoveStart`（无额外参数）
     - `BattleInputCmd_MoveForward (2)` -> `Moba.BattleInputArgs_MoveForward`（`moveSpeed`, `LogicVector3 dst`, `mode`）
     - `BattleInputCmd_MoveEnd (3)` -> `Moba.BattleInputArgs_MoveEnd`（无额外参数）
   - **主动技能 / 大招 / 召唤师技能 / 回城技能**（`PlaySkill`、`SkillManager::OnCastSkill`、`ArrowSkillIndicator`、`CircSkillIndicator`、`CircSkillSelector`、`FanSkillIndicator`、`NormalSkillIndicator`、`RectangleSkillIndicator`、`VerRectSkillIndicator`、`Mediator::CreateSkillInput`）：
     - `BattleInputCmd_PlaySkill (4)` -> `Moba.BattleInputArgs_PlaySkill`（`int32 skillID`, `bool bManual`, `LogicVector3 dst`, `LogicVector3 dir`）
     - *注：回城与召唤师技能在战斗内均作为独立 `skillID` 挂载于 `PlaySkill` 槽位，统一走 `BattleInputCmd_PlaySkill (4)`！*
   - **普攻 / 集火按钮**（`Mediator::CreateFocusInput`）：
     - `BattleInputCmd_Focus (5)` -> `Moba.BattleInputArgs_Focus`
   - **目标锁定模式切换**（`Mediator::CreateLockInput`、`BattleInputHander::HandleLock`）：
     - `BattleInputCmd_Lock (6)` -> `Moba.BattleInputArgs_Lock`（`LockType`: `LockAny=0`, `LockHero=1`, `LockDogFace=2`）
   - **点选屏幕/头像切目标**（`BattleActorPicker::PickSrceen`、`HeroHeadIconMgr::OnFriedModePressUp`、`Mediator::CreatePickInput`）：
     - `BattleInputCmd_Pick (7)` -> `Moba.BattleInputArgs_Pick`（`int32 actorID`）

2. **旁路操作（PVC 模式下绕过 `CurrentInputCollection`，联机必须拦截并转为帧指令！）**：
   - **强制停止移动旁路**：`Moba.Battle::SendCmd_MoveEnd()`（IL 行 `1254567`，在 `BattleDriver::Pause` 等处调用）直接调用了 `OwnerControlledActor.m_AISystem.AddCmd(input)` 而未走 `CurrentInputCollection`。
   - **快捷买装与商店买卖装备**：
     - 快捷购买：`MAMI.MobaGameHeroInfo::SendQuickBuyArm(uint32 armId)`（IL 行 `1627155`）在 `MobaGameType.gameType == 0 (PVC)` 时直接调用 `Moba.BattleInfo::BuyArm(armId, actorInfo, money, out modMoney)` 修改属性与金币；
     - 商店面板购买/出售/买属性书：`Moba.GameShopingPanelCtrl::_Buy()`（行 `1693618`）、`_Sell()`（行 `1693843`）、`_BuyAttr()`（行 `1694022`）同样在 `gameType == 0` 时直接本地执行 `BattleInfo::BuyArm` / `SellArm` / `BuyAttrArm`。
   - **技能升级加点**：
     - `PlaySkill::ClickAddLevel(GameObject)`（行 `1697493`）调用 `Moba.BattleSkillPtSystem::UseSkillPoint(ActorInfo, uint32 spellPoint, int32 spellId, bool player)`（`BattlePvcMobaSkillPtSystem` 直接本地扣技能点并升级技能等级）。
   - **小地图快捷信号**：
     - `Moba.MobaMiniMap`（`ClickMap` / `Attack` / `Defence`）在本地通过 `Messenger` 广播 `"AddMapSignalPoint"`（`int32, int32, int32`）与 `"AddPlayerSignal"`（`ActorInfo, int32`），未跨网同步。
   - **自动战斗 / AI 托管开关**：
     - 玩家主动点自动战斗或断线托管：`Moba.BattleActor::EnableAutoAI(bool)`。

#### （3）原生二进制编码器与多玩家指令消费链（`NetSyncCode` -> `Battle::HandleInput`）
- **原生 40 字节定长指令结构 `Moba.comm_sync_struct`**（IL 行 `552044-552058`）：
  ```csharp
  public struct comm_sync_header { public int count; } // 4 Bytes
  public struct comm_sync_struct {                     // 40 Bytes (10 x int32)
      public int cmd_id;     // 指令类型 (1..7 原生 BattleInputCmdID, 16..21 扩展指令)
      public int player_id;  // 玩家槽位/PlayerId (对应 BattlePlayerManager 中的 playerId)
      public int frame_cnt;  // 逻辑帧号
      public int t1, t2, t3, t4, t5, t6, t7; // 定点参数 (如 skillID, bManual, dst.x/y/z, dir.x/z)
  }
  ```
  *核验细节*：`BattleInputArgs_PlaySkill::EnCode` 中 `t1 = skillID`，`t2 = bManual ? 1 : 0`，`t3 = dst.x`，`t4 = dst.y`，`t5 = dst.z`，`t6 = dir.x`，`t7 = dir.z`（MOBA 平面方向向量 `dir.y == 0`，`DeCode` 原生还原 `dir = new LogicVector3(t6, 0, t7)`）。
- **多玩家消费路由（`Moba.Battle::OnFixedUpdate` -> `HandleInput`）**：
  1. `DoLogicFrame` 调用 `Moba.Battle::OnFixedUpdate(int32 elapsedTime, int32 dtFrame, BattleInputCollection inputs)`；
  2. `Battle::HandleInput(inputs)` 遍历每条 `BattleInput`，按 `cmdId` 分发至 `Moba.BattleInputHander` 的静态处理器（`HandleMoveStart` / `HandleMoveForward` / `HandleMoveEnd` / `HandlePlaySkill` / `HandleFocus` / `HandleLock` / `HandlePick`）；
  3. **每个处理器内部均原生执行**：
     ```csharp
     BattlePlayer player = battle.PlayerManager.GetPlayerById(input.playerID);
     BattleActor actor = player.GetControlledActor();
     BattleInputHander.AddCmdToAI(battle, actor, input); // -> actor.m_AISystem.AddCmd(input)
     ```
  4. 紧接着在同一逻辑帧内，`RedTeam.OnFrame` -> `BlueTeam.OnFrame` -> `WhiteTeam.OnFrame` -> `SkillFlowMgr.LogicUpdate` 依次消费各英雄 `m_AISystem` 中的指令并推进定点物理、技能伤害与 `PVCSpawnMgr` 刷怪！
  这意味着：**只要在开局时把本局所有真人玩家都按统一 `playerId` 注册进 `BattlePlayerManager`，原版 `BattleInputHander` 无需改动一行路由逻辑就能同时驱动全房间所有真人英雄！**

---

## 3. 跨机确定性（Determinism）风险清单与同步消解方案

在异地不同手机（不同帧率、不同启动时长、红蓝不同阵营视角）上并行跑 `PVCMobaBattle` Lockstep，以下 **8 项经反编译实锤的非确定性因素**会导致失步（Desync），必须在 Phase 2 客户端补丁中逐一封死：

| 编号 | 风险源（真实类与方法定位） | 失步机理 | 确定性消解方案 |
| --- | --- | --- | --- |
| **D-01** | **战斗核心随机序列未设种子**<br>`Moba.Battle::m_BattleRand` (`MAMI_Logic.RandSeq`)，`MAMI_Logic.DamageCalculator::CriCoe` 调用 `Battle.Rand.NextRange` 判定暴击 | `GameContext::InitLocalTeam` 与 `PvpBattleTest` 均把 `bcparams.randSeed` 硬编码为 `0`，且 `Battle::OnInit` `new RandSeq()` 后未调用 `BeginRandom(seed)` | 服务端在 `BattleInit` 下发 `uint32 random_seed`；客户端在 `Battle::OnInit()` 末尾立即调用 `this.m_BattleRand.BeginRandom((long)random_seed)`。 |
| **D-02** | **`System.Random` 无参构造取本地 `Environment.TickCount`**<br>`Moba.BattleRandMgr::.ctor`、`Moba.AIMapPathSystem::.ctor`、`Moba.BevActionFollowTarget`、`BevActionPveEscape`、`BevActionPveMeansFight`、`BevActionPveSeekPath`、`BevActionSeekTarget`、`BevActionSoftBuff`、`Moba.Skill.GetAroundPosNode::.cctor` 及 `Moba.Skill.*` 随机位置节点 | 无参 `new System.Random()` 以设备开机毫秒数为种子，双端人机走位、逃跑选点、环绕寻路、技能随机偏移会在第 1 次触发时立刻分叉 | 新增确定性随机管理器 `WemobaLanDetRandom`，在每局 `BattleInit` 时以 `random_seed` 派生固定子种子，重置 `BattleRandMgr.Inst.mRand = new System.Random(seed ^ 0x101)`，并将上述 AI 行为节点与技能节点的 `System.Random` 构造函数统一替换为带确定性种子的实例（或重定向到 `Battle.Rand.NextRange`）。 |
| **D-03** | **`UnityEngine.Random::Range` 混入战斗与开局逻辑**<br>① 开局前：`GodxBotRoster::Begin` / `PickSkin` / `ShowFrame`<br>② 战斗中：`Moba.AIMapPathSystem::GetHeroPvpPathID`、`Moba.Skill.RandomSelect` / `RandomSummonPosNode` / `RandomValidPosNode` | `UnityEngine.Random` 是全局状态，UI 提示（`UIGlobalMethods::GetRandomLoadingDescribeDict`）与特效（`EffectRandomPlay`）也会调用它，任何渲染帧差异都会污染全局随机序列 | ① 联机模式下**禁用客户端本地 `GodxBotRoster` 随机选皮肤/名字**，全员阵容、人机英雄 ID、人机皮肤 ID、人机昵称由服务端在 `BattleInit` 一次性生成下发；<br>② 战斗逻辑内的 `AIMapPathSystem::GetHeroPvpPathID` 与 `Moba.Skill.Random*` 节点改为调用 `Battle.Rand.NextRange(min, max)`，与渲染层 `UnityEngine.Random` 彻底物理隔离！ |
| **D-04** | **红蓝阵营视角倒置与 `ActorId` 分配顺序**<br>离线版 `PVPHeroSelectCtrl::CheckStart` 恒把本地玩家塞入 `myTeam[0]`（蓝方 0 号），`LocalBattleDriver::Start` 硬编码绑 `BlueTeam.Members[0]` | 若红方玩家在自己手机上把自己放进 `BlueTeam`，双端地图坐标、出生点、`BattleCreator::GenObjID` 与 `BattleActorManager::get_NextActorId()` 自增序号会完全错乱 | **全员统一世界阵营视图**：服务端定义权威 `BlueTeam[0..N-1]` 与 `RedTeam[0..N-1]` 槽位顺序，所有客户端严格按相同顺序执行 `InitLocalTeam(blueHeroes, redHeroes)`，保证每个英雄/小兵/野怪的 `ActorId` 双端 100% 一致；在 `WemobaLanLockstepDriver::Start()` 中为所有槽位创建 `BattlePlayer(playerId = slotIndex)`，仅将本地玩家的 `mySlotIndex` 设为 `SetControlPlayerId` / `SetControlTeamType` / `OwnerPlayerObjID`，且**仅对 `isBot == true` 的槽位开启 `EnableAutoAI(true)`、自动买装与自动加点**（真人槽位必须 `EnableAutoAI(false)` 且关闭 `AIPVPArm` 自动出装！）。 |
| **D-05** | **离线难度敌方属性加成方向相反**<br>`Moba.BattleHero::ApplyEnemyDifficultyStats()`（IL 行 `1269769`）判断 `!BattleUitls.IsPlayerTeam(this)` 给「敌方」加 5%/10% 血量/物攻/法强 | 蓝方客户端的 `IsPlayerTeam` 为蓝方（给红方人机加属性），红方客户端的 `IsPlayerTeam` 为红方（给蓝方人机加属性），双端人机基础面板直接不一致！ | 联机模式下在 `BattleHero::ApplyEnemyDifficultyStats()` 开头判断 `if (WemobaLanSession.IsOnlineGame) return;`（或统一按服务端下发的固定阵营掩码加成，第一阶段建议联机模式直接跳过离线单机难度加成，保持 100% 公平标准面板）。 |
| **D-06** | **本地宝石页读取不一致**<br>`MAMI_Logic.ActorInfo::InitHeroDataStoneAttibute` -> `VersusStones39::SelectPage` / `ReadScheme` 读取各自手机本地 `PVPStoneCache` | 客户端 A 无法知晓客户端 B 本地保存的 `PlayerPrefs` 宝石方案，若各自读本地 `PVPStoneCache` 会导致双方计算的英雄初始面板失步 | `JoinRoom` / 选人确认时客户端上报当前所选英雄的 6 个宝石槽 ID `int32[6]`（或第一阶段服务端 `BattleInit` 为每个槽位统一下发 `int32[6] stone_ids`），联机模式下 `VersusStones39::ReadScheme` 直接从 `WemobaLanSession` 缓存的该槽位权威 `stone_ids` 构造 `MOBAProtocol.StoneScheme`！ |
| **D-07** | **分帧开关 `HalveFram` 与多帧追赶步长 `dtFrame`**<br>`LocalBattleDriver::UpdateLogic` 读取 `GameContext.HalveFram`（拆成 `FrameTick1` + `FrameTick2`），且离线追帧允许单次 `dtFrame = Mathf.Min(diff, 5)` | 若一端开启分帧而另一端未开启，或一端以 `dtFrame=3` 合并跑一帧而另一端跑 3 次 `dtFrame=1`，物理碰撞和技能帧触发点会彻底发散 | 联机锁步驱动中**强制关闭分帧**（固定走整帧 `Battle.OnFixedUpdate`），且每次消费一个服务端 `FrameBroadcast(frameNo)` **严格固定传 `dtFrame = 1`**（网络抖动积压多帧时，通过 `while` 循环逐帧执行 `dtFrame = 1`，绝不合并 `dtFrame > 1`！）。 |
| **D-08** | **开局加载完成不同步与旁路输入时机**<br>设备加载地图快慢相差数秒；装备购买、技能加点、暂停 `SendCmd_MoveEnd` 原生不在帧队列内 | 加载快的一方提前刷兵跑帧，或买装/加点在不同逻辑帧生效，必然失步 | ① **全员加载屏障**：场景与英雄创建完毕后 `m_bBattleRuning = false` 挂起在 Frame 0，发送 `BattleLoaded` 给服务端，收齐全体真人 `BattleLoaded` 并收到服务端 `BattleStart` 后才启动 Tick；<br>② **全操作入帧**：买装、卖装、买属性书、技能加点、托管切换、强制停步全部拦截为扩展帧指令，仅在收到服务端 `FrameBroadcast` 的对应逻辑帧内统一执行！ |

*(附注：`MAMI_Logic.LogicVector3::get_magnitudeD4` / `Rotate` 内部调用了 `System.Math.Sqrt/Sin/Cos(double)` 后立即截断为 `int32` 定点数 D4；在 Android ARMv7/ARM64 IEEE-754 硬件 FPU 上基本运算满足跨机一致，但仍建议在 `FrameInput` 中每 30 帧附带一次所有英雄 `HP + Pos(x,z)` 的 `uint32 state_hash` 供服务端实时校验告警。)*

---

## 4. 最小侵入联机协议契约（对齐服务端 `42.194.211.103`）

### 4.1 传输层选型与统一二进制帧头

- **传输协议**：**单条 TCP 长连接**（直连 `42.194.211.103:<PORT>`，连接建立后立即设置 `Socket.NoDelay = true` 开启 `TCP_NODELAY`，禁用 Nagle 算法）。
  - *选型依据*：经 `monodis --typedef System.dll` 核验，APK 内置精简版 `System.dll` **不含 `TcpClient` / `UdpClient`**，仅含原生 `System.Net.Sockets.Socket` 与 `System.Net.IPEndPoint`；且 15 FPS（66.67ms/帧）的 MOBA 锁步在开启 `TCP_NODELAY` 的国内云服务器转发下（RTT 20~50ms）天然保证**帧包严格有序、零丢包补洞复杂度**，开发与排障成本最低。
- **统一包头（8 Bytes，Little-Endian）**：
  ```text
  +---------------+---------------+---------------+-------------------------------+
  | Magic (2B)    | Version (1B)  | MsgType (1B)  | PayloadLen (4B, uint32 LE)    |
  | 0x4D 0x42 "MB"| 0x01          | 0x01 .. 0x3F  | 0 .. 65535                    |
  +---------------+---------------+---------------+-------------------------------+
  | Payload (PayloadLen Bytes, Little-Endian Binary)                              |
  +-------------------------------------------------------------------------------+
  ```
  *所有字符串采用 `uint16 byteLen + UTF-8 bytes` 编码；所有整型采用 Little-Endian。*

### 4.2 联机全流程状态机

```text
[离线大厅 Offline Lobby]
   │  (玩家点击 PVP 界面新增/复用的「联机开黑」入口，输入昵称/服务器地址连接 42.194.211.103)
   ▼
[TCP Connected] ──(C2S_HELLO 0x01)──► [Authenticated] ◄──(S2C_HELLO_ACK 0x81:分配 session_id / player_uid)
   │
   ├── 创建房间 (C2S_CREATE_ROOM 0x02: mode=1v1/3v3/5v5, map_id) ──┐
   └── 加入房间 (C2S_JOIN_ROOM 0x03: 6位数字房间码 room_code)   ──┼──► [InRoom 房间准备态]
                                                                  │    ◄── S2C_ROOM_STATE (0x82) 全量房间快照广播
   ┌──────────────────────────────────────────────────────────────┘
   │ 在 [InRoom] 状态下（客户端渲染房间/选人面板）：
   │  • 房主切模式 (1v1 / 3v3 / 5v5) / 开关人机补位: C2S_ROOM_SET_MODE (0x04)
   │  • 玩家换阵营/换槽位 (Blue 0..N-1 / Red 0..N-1): C2S_ROOM_SWITCH_SLOT (0x05)
   │  • 玩家选英雄 + 皮肤 + 召唤师技能 + 6槽宝石ID:    C2S_ROOM_UPDATE_LOADOUT (0x06)
   │  • 房主在空位增删人机 / 指定人机英雄:             C2S_ROOM_SET_BOT (0x07)
   │  • 退出房间:                                     C2S_LEAVE_ROOM (0x08)
   │  (每次变更服务端校验后广播最新 S2C_ROOM_STATE 0x82)
   ▼
[房主点击开局] ──(C2S_START_GAME_REQ 0x09)──► 服务端锁定房间：
   • 若开启「人机补位」，服务端为空缺槽位从合法英雄池不重复随机分配 `hero_id`、合法 `skin_id`、机器人昵称与默认宝石；
   • 服务端生成 32 位非零随机种子 `random_seed`；
   • 广播权威开局包 **S2C_BATTLE_INIT (0x83)**！
   ▼
[BattleLoading 地图与实体加载态]
   • 客户端收到 S2C_BATTLE_INIT：
     1) 按服务端下发的权威 `BlueSlots[0..N-1]`、`RedSlots[0..N-1]` 构造 `MBHeroData[]`（不再调用 `GodxBotRoster` 本地随机），写入 `GameContext.InitLocalTeam` 与 `GameContext.InitMap(map_id)`；
     2) 切入 `"MobaEntry"` -> `WemobaLanLockstepDriver` + `PVCMobaCreator` -> 加载地图并创建全部英雄；
     3) `BattleDriver.m_bBattleRuning = false` 停在 Frame 0，向服务端发送 **C2S_BATTLE_LOADED (0x0A)**。
   ▼
[全员加载屏障解除] ◄── 服务端收齐所有真人槽位 `C2S_BATTLE_LOADED`（或超时 30s 将未加载者标为托管），广播 **S2C_BATTLE_START (0x84)**！
   ▼
[LockstepRunning 15Hz 严格帧同步态] (Tick = 66.67ms, FrameNo = 1, 2, 3, ...)
   • 客户端采集操作立即发送 **C2S_FRAME_INPUT (0x10)**（含 1..K 条 40 字节 `Moba.comm_sync_struct` 指令）；
   • 服务端每个 Tick (66.67ms) 汇总当前 Tick 窗口收到的所有玩家指令，重写权威 `player_id` 与 `frame_cnt = serverFrameNo`，向全员广播 **S2C_FRAME_BROADCAST (0x90)**（无操作时广播 `cmd_count = 0` 的 6 字节极简空帧包）；
   • 客户端仅按收到的连续 `S2C_FRAME_BROADCAST` 顺序逐帧调用 `DoServerLogicFrame(frameNo, cmds)`（`dtFrame = 1`）。
   • 若某真人断线，服务端在下一帧自动注入一条 `CMD_EXT_SET_AUTO_AI(player_id, enable=1)` 帧指令广播给全员，无缝转为同步人机托管！
   ▼
[BattleSettled 结算返回态]
   • 任一方基地被毁触发 `PvcMobaPhase_Complete`，客户端发送 **C2S_BATTLE_END (0x12)**（含胜负方与帧号）；
   • 服务端收到后将房间置回 `InRoom`（或销毁对局会话）并下发 **S2C_BATTLE_END_ACK (0x92)**；
   • 客户端展示原版结算面板 `ResultFrameCtrl`，点击返回后回到离线大厅或房间面板。
```

### 4.3 核心报文二进制载荷定义

#### （1）房间与开局控制报文（`0x01..0x0A` / `0x81..0x84`）

1. **`C2S_HELLO (0x01)` / `S2C_HELLO_ACK (0x81)`**
   - `C2S_HELLO`：`uint32 client_build` (`55`), `uint64 local_role_id` (`Moba.RoleInfoCache.playerID`), `string nickname`。
   - `S2C_HELLO_ACK`：`uint8 code` (`0=OK`), `uint32 conn_id`, `uint32 server_time_sec`。

2. **`C2S_CREATE_ROOM (0x02)` / `C2S_JOIN_ROOM (0x03)` / `S2C_ROOM_STATE (0x82)`**
   - `C2S_CREATE_ROOM`：`uint8 team_size` (`1` / `3` / `5`), `int32 map_id`, `uint8 auto_fill_bots` (`0` / `1`), `uint8 match_type` (`0`=标准对战, `8`=克隆等)。
   - `C2S_JOIN_ROOM`：`string room_code`（6 位数字码，如 `"839204"`）。
   - `S2C_ROOM_STATE`：
     - `string room_code`（6 位房间码）
     - `uint32 host_conn_id`（房主连接 ID）
     - `uint8 team_size`（`1` / `3` / `5`，总槽位数为 `2 * team_size`）
     - `int32 map_id`（对应 `BattleServerLogicCtrl.iMapID` 与 `MainlandPlayType`）
     - `uint8 match_type`、`uint8 auto_fill_bots`
     - `uint8 slot_count`（固定 `2 * team_size`：前 `team_size` 个为蓝方 `camp=1`，后 `team_size` 个为红方 `camp=0`），每个 `RoomSlot` 结构：
       - `uint8 slot_index` (`0 .. 2*team_size - 1`)
       - `uint8 player_id` (`slot_index + 1`，即 `1 .. 10`，直接作为战斗内 `Moba.BattlePlayer.PlayerId`！)
       - `uint8 slot_state` (`0=Empty`, `1=Human`, `2=Bot`)
       - `uint32 conn_id`（真人连接 ID，Bot/Empty 为 `0`）
       - `string nickname`
       - `int32 hero_id`（未选为 `0`）
       - `uint32 skin_id`（默认皮为 `0`）
       - `uint32 summoner_skill_1`, `uint32 summoner_skill_2`
       - `int32[6] stone_ids`（6 个宝石槽位配置 ID，来自玩家当前英雄激活的 `MOBAProtocol.StoneScheme.StoneSlotList`）
       - `uint8 ready` (`0` / `1`)

3. **`C2S_ROOM_SET_MODE (0x04)` / `C2S_ROOM_SWITCH_SLOT (0x05)` / `C2S_ROOM_UPDATE_LOADOUT (0x06)` / `C2S_ROOM_SET_BOT (0x07)` / `C2S_START_GAME_REQ (0x09)`**
   - `0x04`：`uint8 team_size`, `int32 map_id`, `uint8 auto_fill_bots`, `uint8 match_type`（仅房主可调）。
   - `0x05`：`uint8 target_slot_index`（换阵营/换位置）。
   - `0x06`：`int32 hero_id`, `uint32 skin_id`, `uint32 summoner_skill_1`, `uint32 summoner_skill_2`, `int32[6] stone_ids`, `uint8 ready`。
   - `0x07`：`uint8 slot_index`, `uint8 enable_bot` (`0`=清空, `1`=放置AI), `int32 bot_hero_id` (`0`=由服务端开局随机), `uint32 bot_skin_id`。
   - `0x09`：无额外字段（房主请求开局，服务端校验所有真人已选 `hero_id != 0`）。

4. **`S2C_BATTLE_INIT (0x83)`（权威开局载荷）**
   - `uint32 battle_id`
   - `uint32 random_seed`（非零随机种子，用于初始化 `Battle.m_BattleRand` 及所有 AI/技能确定性随机源）
   - `uint8 logic_fps`（固定 `15`）
   - `uint8 team_size`（`1` / `3` / `5`）
   - `int32 map_id`
   - `uint8 mainland_play_type`（`MobaResDBMeta.MainlandPlayType`：1v1=`5`, 3v3=`3`, 5v5=`9` 等，保证全员一致）
   - `uint8 match_type`
   - `uint8 my_player_id`（服务端按接收者连接填好的本机 `player_id`，`1..10`，客户端无需自己猜测！）
   - `uint8 slot_count`（`2 * team_size`，无空位——空位若开补位已由服务端填好确定性 Bot，若未开补位则仅含实际参战槽位），每个 `BattleSlotInit`：
     - `uint8 camp` (`1=BlueTeam`, `0=RedTeam`)
     - `uint8 team_slot_index` (`0 .. team_size-1`)
     - `uint8 player_id` (`1 .. 10`)
     - `uint8 is_bot` (`0=Human`, `1=Bot`)
     - `uint64 role_uid`
     - `string nickname`
     - `int32 hero_id`
     - `uint32 skin_id`
     - `uint32 summoner_skill_1`, `uint32 summoner_skill_2`
     - `int32[6] stone_ids`

5. **`C2S_BATTLE_LOADED (0x0A)` / `S2C_BATTLE_START (0x84)`**
   - `C2S_BATTLE_LOADED`：`uint32 battle_id`, `uint8 my_player_id`。
   - `S2C_BATTLE_START`：`uint32 battle_id`, `uint32 start_server_ms`。

#### （2）帧同步核心报文（直接复用原版 40 字节 `Moba.comm_sync_struct`！）

为做到**客户端改动最小、序列化零反射/零 GC、100% 兼容原版 `BattleInput.EnCode / CreateBySyncData`**，`FrameInput` 与 `FrameBroadcast` 的指令条目直接采用原版 `Moba.comm_sync_struct` 的 **10 × `int32`（40 字节 Little-Endian）** 二进制布局！

1. **`C2S_FRAME_INPUT (0x10)`**：
   ```text
   uint32 battle_id       (4B)
   uint32 client_frame_no (4B, 客户端当前看到的最新帧号，仅供参考/统计 RTT)
   uint32 state_hash      (4B, 可选：每 30 帧填一次全体英雄 HP^Pos 校验和，其余帧填 0)
   uint16 cmd_count       (2B, 1 .. 32)
   comm_sync_struct[cmd_count] (cmd_count * 40B)
   ```
   *优化策略*：客户端**仅在当帧有产生本地输入时**才发送 `C2S_FRAME_INPUT`（无操作时不发空包，大幅节省上行包量；摇杆拖动期间在每个逻辑帧间隔 `66ms` 内最多合并发送最新一条 `MoveForward`，避免 60FPS 渲染帧刷爆上行队列）。

2. **`S2C_FRAME_BROADCAST (0x90)`**：
   ```text
   uint32 frame_no        (4B, 服务端单调递增权威逻辑帧号：1, 2, 3, ...)
   uint16 cmd_count       (2B, 0 .. 128；当全员本帧无操作时整个 Payload 仅 6 字节！)
   comm_sync_struct[cmd_count] (cmd_count * 40B，服务端强制用发送者真实绑定槽位覆写 player_id，用 frame_no 覆写 frame_cnt，并按 player_id 升序稳定排序)
   ```

3. **`Moba.comm_sync_struct` 指令码全表（原版 `1..7` 原生直通 + `16..21` 旁路纳管扩展）**：

| `cmd_id` | 常量名 | 来源 | `t1..t7` 参数映射（全部 `int32`） | 消费方式 |
| --- | --- | --- | --- | --- |
| `1` | `BattleInputCmd_MoveStart` | 原版 `BattleInputCmdID` | 全 0 | 原生 `BattleInput.CreateBySyncData` -> `Battle.HandleInput` |
| `2` | `BattleInputCmd_MoveForward` | 原版 `BattleInputCmdID` | `t1=moveSpeed`, `t2=dst.x`, `t3=dst.y`, `t4=dst.z` | 原生 `BattleInput.CreateBySyncData` -> `Battle.HandleInput` |
| `3` | `BattleInputCmd_MoveEnd` | 原版 `BattleInputCmdID`（含纳管 `Battle::SendCmd_MoveEnd`） | 全 0 | 原生 `BattleInput.CreateBySyncData` -> `Battle.HandleInput` |
| `4` | `BattleInputCmd_PlaySkill` | 原版 `BattleInputCmdID`（普攻技能/大招/回城/召唤师技能） | `t1=skillID`, `t2=bManual(0/1)`, `t3=dst.x`, `t4=dst.y`, `t5=dst.z`, `t6=dir.x`, `t7=dir.z` | 原生 `BattleInput.CreateBySyncData` -> `Battle.HandleInput` |
| `5` | `BattleInputCmd_Focus` | 原版 `BattleInputCmdID`（普攻按键） | 全 0 | 原生 `BattleInput.CreateBySyncData` -> `Battle.HandleInput` |
| `6` | `BattleInputCmd_Lock` | 原版 `BattleInputCmdID` | `t1=lockType (0/1/2)` | 原生 `BattleInput.CreateBySyncData` -> `Battle.HandleInput` |
| `7` | `BattleInputCmd_Pick` | 原版 `BattleInputCmdID`（点选目标） | `t1=targetActorID` | 原生 `BattleInput.CreateBySyncData` -> `Battle.HandleInput` |
| `16` | `CMD_EXT_BUY_ARM` | 拦截 `SendQuickBuyArm` / `GameShopingPanelCtrl::_Buy` | `t1=(int)armId` | `WemobaLanLockstepDriver` 按 `player_id` 取英雄 `actorInfo`，调用 `BattleInfo::BuyArm((uint)t1, actorInfo, money, out mod)` |
| `17` | `CMD_EXT_SELL_ARM` | 拦截 `GameShopingPanelCtrl::_Sell` | `t1=(int)armId` | 按 `player_id` 调用 `BattleInfo::SellArm((uint)t1, actorInfo, money, out mod)` |
| `18` | `CMD_EXT_BUY_ATTR_ARM` | 拦截 `GameShopingPanelCtrl::_BuyAttr` | `t1=(int)attrArmId` | 按 `player_id` 调用 `BattleInfo::BuyAttrArm((uint)t1, actorInfo, money, out mod)` |
| `19` | `CMD_EXT_UPGRADE_SKILL` | 拦截 `PlaySkill::ClickAddLevel` | `t1=spellId`, `t2=(int)spellPoint(1)` | 按 `player_id` 调用 `battle.GetBattleSkillPtSystem().UseSkillPoint(actorInfo, (uint)t2, t1, isLocalPlayer)` |
| `20` | `CMD_EXT_MINIMAP_SIGNAL` | 拦截 `MobaMiniMap` 信号点击 | `t1=signalType`, `t2=worldX_D4`, `t3=worldZ_D4` | 同阵营客户端触发 `Messenger.Broadcast("AddMapSignalPoint", ...)` / `"AddPlayerSignal"` |
| `21` | `CMD_EXT_SET_AUTO_AI` | 玩家切换自动战斗 / 服务端检测断线注入 | `t1=enable(0/1)` | 按 `player_id` 取英雄执行 `actor.EnableAutoAI(t1 != 0)` 并同步开关 `AIPVPArm` 自动买装 |

4. **心跳与断线重连/结算报文**：
   - `C2S_PING (0x11)` / `S2C_PONG (0x91)`：`uint32 client_ms`, `uint32 server_ms`（每 2 秒一次，驱动战斗右上角 `PingDelay` 真实毫秒数显示）。
   - `C2S_BATTLE_END (0x12)` / `S2C_BATTLE_END_ACK (0x92)`：`uint32 battle_id`, `uint32 end_frame_no`, `uint8 win_camp`。

---

## 5. Phase 2 客户端补丁 Hook 清单与 Unity Mono 2.0 铁律

下一阶段（客户端补丁注入）沿用 `wemoba-offline-patches` 验证成熟的 **Mono.Cecil 0.11.x 字节码注入架构**：将联机逻辑内聚到新增静态/驱动类中，对原版类只做**单行前缀转发（Early-Return Hook）**。

### 5.1 需新增的核心类（注入 `Assembly-CSharp.dll` 根命名空间）

1. **`WemobaLanSocket`**
   - 基于 `[System]System.Net.Sockets.Socket`（`AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp`）实现非阻塞轮询收发（`Socket.Blocking = false` 或后台接收线程 + `object` 锁环形队列），处理 8 字节 `"MB"` 帧头拆包粘包与 `BinaryReader` / `BinaryWriter` 序列化。
2. **`WemobaLanSession`**
   - 全局联机状态机（`IsOnlineRoom`、`IsOnlineGame`、`ServerHost = "42.194.211.103"`、`RoomCode`、`MyPlayerId`、`BattleInitData`、待发帧指令缓冲 `List<Moba.comm_sync_struct>`、已收服务端帧队列 `Queue<LanFramePacket>`）。
3. **`WemobaLanRoomOverlay`（MonoBehaviour，`DontDestroyOnLoad`）**
   - 极简高可靠建房/加房/选阵营/人机补位交互面板（可基于 Unity 原生 `OnGUI` 高分屏缩放或复用 `PVPSystemCtrl` / `PVPHeroSelectCtrl` 事件钩子）：提供「创建房间 / 输入 6 位房间码加入 / 1v1·3v3·5v5 切换 / 蓝红阵营槽位点击换边 / 人机补位开关 / 打开原版 `PVPHeroSelectCtrl` 选英雄皮肤宝石后回填槽位 / 房主点击开局」全流程操作。
4. **`WemobaLanLockstepDriver`（继承 `Moba.BattleDriver`）**
   - 替代联机对局中的 `Moba.LocalBattleDriver`：
     - `Start()`：遍历 `BlueTeam.Members` 与 `RedTeam.Members`，按 `BattleInit` 槽位为**所有参战英雄**调用 `PlayerManager.CreatePlayer(slot.player_id, slot.nickname)` + `AddBattleActor`，仅把 `slot.player_id == WemobaLanSession.MyPlayerId` 绑定为 `SetControlPlayerId` / `SetControlTeamType` / `GameContext.OwnerPlayerObjID` / `InitPlayerArmShop`；对真人槽位强制 `EnableAutoAI(false)` 并关闭其 `AIPVPArm` 自动出装，仅对 `slot.is_bot == 1` 开启 AI；随后将 `m_bBattleRuning` 置 `false` 并发送 `C2S_BATTLE_LOADED`。
     - `CaptureAndSendLocalInputs()`：在每帧将 `mCurrentInputCollection` 中本地采集到的 `BattleInput`（修正 `input.playerID = MyPlayerId`）调用 `input.EnCode(ref comm_sync_struct)` 合并进 `WemobaLanSession` 待发列表，清空 `mCurrentInputCollection`，连同当帧拦截到的扩展指令（`16..21`）打包发送 `C2S_FRAME_INPUT`。
     - `OnFixedUpdate()` / `OnUpdate()`：轮询 `WemobaLanSocket`；收到 `S2C_BATTLE_START` 后置 `m_bBattleRuning = true`；当 `LanFramePacket` 队列存在 `frame_no == lCurrFrame + 1` 时，解码 `1..7` 指令填入当帧 `mLastInputCollection`、依次执行 `16..21` 扩展指令，按整数公式计算 `lCurrFrameInterval = (nextFrame*10000L/15) - (currFrame*10000L/15)`，以固定 **`dtFrame = 1`**（强制不走 `HalveFram`）调用 `CurrentBattle.OnFixedUpdate((int)lCurrFrameInterval, 1, mLastInputCollection)`！若下一帧尚未到达，则本帧严格等待（绝不空跑逻辑帧）。
5. **`WemobaLanDetRandom`**
   - 统一确定性随机数工具：在 `BattleInit` 时接收 `uint32 random_seed`，统一初始化 `Battle.m_BattleRand.BeginRandom`、`BattleRandMgr.Inst.mRand` 以及各 AI 行为树/技能节点的确定性 `System.Random`。

### 5.2 原版/离线基线类精确 Hook 注入点清单

| 序号 | 目标类 | 目标方法精确签名（经 `monodis` 核验） | 注入位置与行为 |
| --- | --- | --- | --- |
| **H-01** | `PVPSystemCtrl` | `void OnShow(object param)`<br>或 `void CreateMobaTeam(UnityEngine.GameObject btn)` / `void PVP1Fuc` / `PVP3Fuc` / `PVPMobaFuc` | 在开房间/联机对战按钮（如 `pvpBtn_createTeam` -> `CreateMobaTeam` 及匹配按钮）入口挂入 `WemobaLanRoomOverlay.Open()`，让玩家直接唤起联机建房/输入 6 位房间码面板，完全不影响离线 `PVE1Fuc/PVE3Fuc/PVE5Fuc` 单机体验。 |
| **H-02** | `PVPHeroSelectCtrl` | `void CheckStart(UnityEngine.GameObject btn)` | 在 `IL_0011`（校验 `heroModel.heroId != 0` 后）插入：`if (WemobaLanSession.OnHeroSelectConfirm(this)) return;`——在联机房间选人态下，将玩家选定的 `heroModel.heroId`、`heroModel.heroSkin`、召唤师技能与当前激活宝石页 `int32[6]` 通过 `C2S_ROOM_UPDATE_LOADOUT` 上报服务端并返回房间等待房主开局（或由 `S2C_BATTLE_INIT` 直接触发进场）。 |
| **H-03** | `PvpBattleTest` | `void Awake()`<br>`void Start()` | `Awake()` 中若 `WemobaLanSession.IsOnlineGame`：将 `GameContext.bcparams.randSeed` 设为 `WemobaLanSession.RandomSeed`；`Start()` 中若 `WemobaLanSession.IsOnlineGame`：实例化 `new WemobaLanLockstepDriver()` 替代 `new Moba.LocalBattleDriver()`（保留 `mBattleCreator = new Moba.PVCMobaCreator()` 不变！）。 |
| **H-04** | `Moba.Battle` | `void OnInit()`<br>`void SendCmd_MoveEnd()` | ① `OnInit()` 末尾：若 `WemobaLanSession.IsOnlineGame`，调用 `this.m_BattleRand.BeginRandom((long)WemobaLanSession.RandomSeed)` 与 `WemobaLanDetRandom.SeedAll(WemobaLanSession.RandomSeed)`；<br>② `SendCmd_MoveEnd()` 开头：若 `WemobaLanSession.IsOnlineGame`，改为推入 `BattleDriver.Instance.CurrentInputCollection` 而非直写 `m_AISystem.AddCmd`。 |
| **H-05** | `Moba.BattleCreator` | `bool IsLocalHero(Moba.BattleTeamType type, Moba.BattleHero hero, int32 index)` | 若 `WemobaLanSession.IsOnlineGame`，按当前槽位是否等于本地玩家所属 `(myCamp, myTeamSlotIndex)` 返回 `true/false`（替代原版离线写死的 `BlueTeam && index == 0`），确保红方玩家的 `InitBattleCamera()` 与 `playerRoleID` 正确绑定到红方英雄！ |
| **H-06** | `Moba.BattlePvcMobaEquipSystem` | `void Run()`<br>`bool InitArmShop(MAMI_Logic.ActorInfo actorInfo, bool player)` | 原版 `BattlePvcMobaEquipSystem::Run()` 会调用 `EnableAllActorArmAI(true, ...)` 给除本地外的英雄开自动买装。联机模式下仅对 `WemobaLanSession.IsBotActor(actorInfo)` 的机器人开启 `AIPVPArm::Enable`，**禁止给远端真人玩家自动乱买装备**！ |
| **H-07** | `MAMI.MobaGameHeroInfo`<br>`Moba.GameShopingPanelCtrl` | `void SendQuickBuyArm(uint32 armId)`<br>`void _Buy()` / `void _Sell()` / `void _BuyAttr()` | 若 `WemobaLanSession.IsOnlineGame`（且当前非帧回放执行态），拦截本地 `BattleInfo::BuyArm/SellArm/BuyAttrArm` 调用，改为调用 `WemobaLanSession.QueueExtCmd(CMD_EXT_BUY_ARM / SELL_ARM / BUY_ATTR_ARM, (int)armId)`，待收到 `S2C_FRAME_BROADCAST` 时在逻辑帧内全员同步执行（本地玩家执行成功后同步刷新商店 UI 与音效）。 |
| **H-08** | `PlaySkill`<br>`Moba.BattleSkillPtSystem` | `void ClickAddLevel(UnityEngine.GameObject obj)`<br>`void AIUseSkillPoint(MAMI_Logic.ActorInfo actorInfo, uint32 spellPoint)` | ① `ClickAddLevel`：联机模式下改为 `WemobaLanSession.QueueExtCmd(CMD_EXT_UPGRADE_SKILL, m_SkillParam.iSkillId, 1)`；<br>② `AIUseSkillPoint`：联机模式下若 `!WemobaLanSession.IsBotActor(actorInfo)` 直接 `return`，禁止系统替远端真人自动加技能点！ |
| **H-09** | `Moba.MobaMiniMap` | `void ClickMap(UnityEngine.Vector2 pickPos, bool dragPick)` / `Attack` / `Defence` | 联机模式下发送小地图信号时同步入队 `WemobaLanSession.QueueExtCmd(CMD_EXT_MINIMAP_SIGNAL, signalType, xD4, zD4)`，同队玩家收到帧广播后显示信号动画与语音。 |
| **H-10** | `Moba.BattleHero`<br>`VersusStones39`<br>`GodxBotRoster` | `void ApplyEnemyDifficultyStats()`<br>`MOBAProtocol.StoneScheme ReadScheme(uint8 page, int32 heroId, string[] presets)`<br>`int32 ActorSlot(Moba.BattleActor actor)` | ① `ApplyEnemyDifficultyStats`：联机模式下直接 `return`；<br>② `VersusStones39::ReadScheme`：联机模式下按当前正在初始化的英雄槽位返回 `BattleInit` 同步的 `int32[6] stone_ids` 构造的 `StoneScheme`；<br>③ `GodxBotRoster`：联机开局前由 `BattleInit` 直接填充 `GodxBotRoster` 的昵称/皮肤槽位表，使头顶名字 `UnitHeadInfo::UpdateName`、加载页卡片与结算页 `ResultData` 自动显示全房间真人与人机的真实昵称和皮肤！ |
| **H-11** | `Moba.AIMapPathSystem`<br>`Moba.BevAction*`<br>`Moba.Skill.Random*` | `int32 GetHeroPvpPathID(Moba.BattleActor)` 及 `BevActionFollowTarget` / `PveEscape` / `PveMeansFight` / `PveSeekPath` / `SeekTarget` / `SoftBuff` / `GetAroundPosNode` 等随机点 | 将无参 `new System.Random()` 替换为 `WemobaLanDetRandom.NewSeededRandom(tag)`，将战斗内 `AIMapPathSystem::GetHeroPvpPathID` 及 `Moba.Skill.Random*` 中的 `UnityEngine.Random::Range(int32, int32)` 替换为 `WemobaLanDetRandom.Range(min, max)`（底层读 `Battle.Rand.NextRange`）。 |

### 5.3 Unity Mono 2.0 与 Mono.Cecil 字节码注入注意事项（必读避坑清单）

1. **精简版 `System.dll` API 边界（实测核验）**：
   - 基线 APK 内 `System.dll` 仅 292 KB，**不存在 `System.Net.Sockets.TcpClient` 与 `UdpClient`**！网络层必须直接调用 `[System]System.Net.Sockets.Socket`、`[System]System.Net.IPEndPoint`、`[System]System.Net.IPAddress`。
   - `mscorlib.dll` 为 Unity 2.0 Profile：严禁使用 `Task`、`async/await`、`ConcurrentQueue<T>`、`String.IsNullOrWhiteSpace`、`Enum.TryParse`、`Tuple`、`ArrayPool` 或复杂 `System.Linq` 扩展方法（仅用基础数组、`List<T>`、`Queue<T>`、`Dictionary<K,V>` 与 `lock`）。
2. **严防 Mono.Cecil 泛型 `MethodSpec` 与跨模块引用错配**：
   - 在向 `Assembly-CSharp.dll` 注入调用泛型方法（例如 `GameObject::AddComponent<T>()`、`Messenger::Broadcast<T>(string, T)`、`List<T>::Add(!0)`、`Queue<T>::Dequeue()`）的 IL 时：
     - 泛型实例方法必须使用 `Mono.Cecil.GenericInstanceMethod` 基于当前 `$module.ImportReference(...)` 构造，且 `List<T>` 成员方法的形参签名必须保留未展开的 `GenericParameter`（`!0`，通过读取开放泛型定义 `TypeDefinition.Methods` 再绑定到 `GenericInstanceType` 的 `MemberReference`），绝不可把具体类型直接塞进 `MethodReference.Parameters` 导致 Mono 2.0 JIT 报 `MissingMethodException` 或 `MethodSpec` 签名校验崩溃！
     - 为降低手写 IL 复杂度，建议参考 `wemoba-offline-patches` 的成熟做法：先用 C# 编译器针对从 APK 提取的原始 `mscorlib.dll` + `System.dll` + `UnityEngine.dll` + `Assembly-CSharp-firstpass.dll` 编译独立辅助源码，再用 `Mono.Cecil` 将新增类克隆合并进 `Assembly-CSharp.dll`，原版方法仅插入 3~5 条非泛型静态 `call` 指令。
3. **短跳转指令溢出保护与反编译回归门禁**：
   - 修改原版已存在方法（如 `PVPHeroSelectCtrl::CheckStart`、`MobaGameHeroInfo::SendQuickBuyArm`）前，若原方法内含 `br.s` / `brfalse.s` / `brtrue.s` / `leave.s`，在插入指令前后必须执行 `Mono.Cecil.Rocks.MethodBodyRocks::SimplifyMacros(body)` 与 `OptimizeMacros(body)`，防止 1 字节有符号偏移量（`-128..127`）溢出损坏跳转目标。
   - 所有新增带局部变量的方法必须显式设置 `method.Body.InitLocals = true`。
   - 每次写出新 `Assembly-CSharp.dll` 后，必须在非 `mscorlib` 的 `MONO_PATH` 下运行 `/opt/homebrew/bin/monodis Assembly-CSharp.dll > /dev/null`，确认 **stderr 零报错、退出码为 0** 后方可打包验证。
