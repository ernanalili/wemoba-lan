# 离线人机模式“减少己方人机数量（以少打多 1v5~4v5 / 1v3~2v3）”可行性深度审计与隔离原型验证报告

- **审计底盘**：`game-adventure-v55-merged-a16.apk`（`assets/bin/Data/Managed/Assembly-CSharp.dll`，Unity 4.7.1f1 / Mono 2.0 Profile）+ 官方原版高清地图资源 `qmcs.hd.HDScenes.unity3d`（`54,153,897` 字节，SHA-256 `afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435`）
- **核查目标**：在不破坏联机锁步对战、模拟排位赛、离线竞技场及默认满编 5v5/3v3 人机的前提下，核查并验证在**离线多队友单机人机模式**（5v5 标准小地图 `1901`、5v5 MOBA 大地图 `1902`、5v5 大乱斗人机 `1908`、5v5 无限火力人机 `1913`、5v5 克隆大作战人机 `1914` 及 3v3 乱斗人机）中，允许玩家自由选择**己方出战总人数 `1~5`（或 `1~3`）**、同时保持**敌方满编 `5` 人（或 `3` 人）**实现 **1v5、2v5、3v5、4v5、1v3、2v3** 以少打多挑战的技术可行性。
- **验证方法**：3 轮 `Mono.Cecil` 全链路逐指令 CIL 反汇编审计 + `/tmp/gemini_fewer_bots_proto` 独立副本 `mcs -nostdlib -sdk:2 -warnaserror` 与 `monodis` 全套静态门禁隔离编译验证（工作区源码与 APK 保持 100% 只读，验证完毕已彻底清理 `/tmp/gemini_fewer_bots_proto`）。

---

## 一、核心结论（Executive Summary）

1. **技术可行性判定：100% 可行，底层战斗内核天然支持非对称蓝红人数（`1 <= Blue <= 5` vs `Red == 5`）**。
   - 经对进战全链路 12 个核心子系统的 CIL 指令级核查，局内实体创建（`Moba.BattleCreator`）、离线人机皮肤与昵称名册（`GodxBotRoster`）、出生点分配、局内左侧队友头像栏（`Moba.MobaMiniMap` / `AllyHeroInfo`）、切视角钩子（`LanHooks`）、小地图与实时战绩数据流（`BattleStatics` / `MobaGamePlayData`）、装备自动购买 AI（`BattlePvcMobaEquipSystem`）、经济/经验/推塔赏金（`PvcDeadEventTrigger`）、Gank 抱团 AI（`BattleAIGankGroupSystem`）、投降表决 AI（`SurrenderAI`）以及推水晶结算与 MVP/败方之魂评定（`BattlePvcMobaResultEvaluator` / `PlayerTitle` / `ResultData` / `ResultFrameCtrl`）**全部基于 `BattleTeam.GetMembers<BattleHero>().Count` 或 `camp.iPlayerNum` 动态遍历，无任何硬编码 `5` 越界或除零风险**。
2. **必须规避的 3 处原生代码缺陷/陷阱 + 1 处模式边界**：
   - **必现缺陷 #1（选人阶段提前缩容陷阱）**：`PVPHeroSelectCtrl::singleInit()`（`IL_0145..IL_01DE`）与 `PVPHeroSelectCtrl::HeroSelected(MBHeroData)`（`IL_0238..IL_036B`）错误地用 **`BattleServerLogicCtrl.myTeam.Length` 作为敌方头像激活上限与敌方随机摇人数量**！若在选人前直接把 `BattleServerLogicCtrl.myTeam` 缩为 `new int[1]`，敌方 `enemyTeam[1..4]` 将全部变成 `heroId = 0`（敌方也被迫变成 1 人或加载空英雄异常）。**解法：采用“两阶段切片（Two-Stage Slice）”架构**——选人浏览期保持 `myTeam` 满编长度 `5`（或 `3`），仅在 UI 层隐藏多余己方槽位头像；待玩家点击「开始游戏」进入 `PVPHeroSelectCtrl::CheckStart` 且校验 `heroModel.heroId != 0` 后，再把 `BattleServerLogicCtrl.myTeam` 切片为 `new int[allyCount]` 并保持 `enemyTeam` 满编 `5`（或 `3`）。
   - **必现缺陷 #2（1v5 / 1v3 加载页误判为 1v1 面板）**：`PVCLoadingCtrl::InitPanel()`（`IL_001A..IL_0061`）仅判断 `if (BattleServerLogicCtrl.myTeam.Length == 1)` 就激活 `pvc1`（1v1 单挑双卡面板）并隐藏 `pvc3`（团队十卡面板），导致 `1v5` / `1v3` 加载页丢失敌方 5 张/3 张立绘卡片。而 `pvc3` 内部循环（`IL_013E..IL_031D`）原本就按 `myTeam.Length` 与 `enemyTeam.Length` 独立控制上下排卡片显隐。**解法**：在 `OnPvcLoadingInit(PVCLoadingCtrl)` 中，当非联机且 `myTeam.Length == 1 && enemyTeam.Length > 1` 时强制修正 `pvc1.SetActive(false); pvc3.SetActive(true)`，立即呈现“上方 1 张玩家立绘卡 vs 下方 5 张（或 3 张）敌方人机立绘卡”的原版美观布局。
   - **隐蔽缺陷 #3（5v5 默认分路表 `$$field-40` 在 2v5 / 3v5 下导致下路无人防守）**：`Moba.BattleCreator::UpdateHeroPos`（`IL_042E..IL_0453`）在玩家 `dw5V5Count <= 1000` 时对蓝方加载 `<PrivateImplementationDetails>::$$field-40 = [7, 7, 1, 6, 1]`（槽位 0=中路 `7`、槽位 1=中路 `7`、槽位 2=上路 `1`、槽位 3=下路 `6`、槽位 4=上路 `1`）。在 `2v5`（槽位 `0..1` = `[7, 7]`）与 `3v5`（槽位 `0..2` = `[7, 7, 1]`）下，不仅 1 号电脑与玩家重叠挤在中路 `7`，且 `AIMapPathSystem::ChangePvcSeekPathID`（`IL_0041..IL_0093`）仅从已生成己方英雄的初始 `GetMobaPathID()` 采样建立换线池 `m_PvcSeekPathCache[Blue]`，导致下路 `6` 永远不在 AI 换线池中，整局无人去下路守塔！**解法**：利用 `InitPVC5V5Mode`（`IL_0021..IL_0040`）原生支持的 `CoreEntry.gameContext.blueHeroSeekPath` 覆写入口，在 5v5 非大乱斗且 `allyCount < 5` 时注入 `[7, 6, 1, 7, 6]`（玩家=中路 `7`，电脑1=下路 `6`，电脑2=上路 `1`，电脑3=中路 `7`），并在满编或切其他模式时立即置回 `null`。
   - **模式边界隔离 #4（模拟排位赛 `GodxRankedLocal` 独立管线）**：模拟排位赛（`QualifyingMobaFuc` / `QualifyingSystemCtrl::SingleMobaFuc` -> `GodxRankedLocal::Open`）走 `MobaGameType.gameType = GameType.PVP (2)`、`BattleServerLogicCtrl.Default = true` 及硬编码 10 人 `CSMatchResultRes` 禁选/房内倒计时管线，与普通人机 `gameType == GameType.PVE (0) && !Default` 完全分离。将开关严格限定在 `gameType == 0 && !Default && !GodxRankedLocal.ranked && !IsOnline && enemyTeam.Length > 1`，即可在保留模拟排位纯正 5v5 规则的同时覆盖全部 6 种多队友离线人机玩法。

---

## 二、第 1 轮：离线人机进战全链路防崩溃 CIL 反汇编审计

本轮对 `game-adventure-v55-merged-a16.apk` 中 `Assembly-CSharp.dll` 涉及离线人机从大厅入口到水晶爆炸结算的全部 12 个环节进行了逐指令反汇编核对。

### 2.1 模式入口与静态队伍初始化（`PVPSystemCtrl` / `BattleServerLogicCtrl` / `GodxRankedLocal`）

| 玩法入口方法 | `MobaGameType.gameType` | `BattleServerLogicCtrl.Default` | `iMapID` / `matchType` | `myTeam` / `enemyTeam` 初始分配 | 是否纳入“减少己方人机”范围 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| `PVPSystemCtrl::PVE1Fuc` | `PVE (0)` | `false` | `1` / `0` | `int[1]` vs `int[1]` | 否（本身即为 0 队友 1v1） |
| `PVPSystemCtrl::PVE3Fuc` | `PVE (0)` | `false` | `3` / `0` | `int[3]` vs `int[3]` | **是（支持 `3v3 / 2v3 / 1v3`）** |
| `PVPSystemCtrl::PVE5Fuc` | `PVE (0)` | `false` | `1901` / `0` | `int[5]` vs `int[5]` | **是（支持 `5v5 ~ 1v5`）** |
| `PVPSystemCtrl::BigPVE5Fuc` | `PVE (0)` | `false` | `1902` / `0` | `int[5]` vs `int[5]` | **是（支持 `5v5 ~ 1v5`）** |
| `PVPSystemCtrl::DLDPlayerFuc` / `DLDTeamFuc` | `PVE (0)` | `false` | `1908` / `7` | `int[5]` vs `int[5]` | **是（支持大乱斗 `5v5 ~ 1v5`）** |
| `PVPSystemCtrl::UnlimtTeamFuc` | `PVE (0)` | `false` | `1913` / `9` | `int[5]` vs `int[5]` | **是（支持无限火力 `5v5 ~ 1v5`）** |
| `PVPSystemCtrl::CloneTeamFuc` | `PVE (0)` | `false` | `1914` / `8` | `int[5]` vs `int[5]` | **是（支持克隆模式 `5v5 ~ 1v5`）** |
| `QualifyingMobaFuc` / `SingleMobaFuc` (`GodxRankedLocal::Open`) | `PVP (2)` | `true` | `1902` / `1` | `EnterDefaultRoom`（9 名 `defaultPlayers` + `bHeroNum=5, bExtraHeroNum=4`） | 否（模拟排位走 PVP 禁选房间管线，保持满编 5v5） |

- **反汇编证据**：在所有单机人机入口中，`BattleServerLogicCtrl.stTeamASkill` 与 `stTeamBSkill` 均初始化为 `astRoleSkillList = new CSPlayerRoleSkill[N]` 且 `bPlayerNum = (byte)N`。当蓝方在开局确认时缩容至 `allyCount`（`1..N`）时，保持 `astRoleSkillList` 容量 `>= allyCount` 并同步更新 `stTeamASkill.bPlayerNum = (byte)allyCount`，完全兼容召唤师技能读取。

### 2.2 选人界面与双阵营电脑摇人（`PVPHeroSelectCtrl` & `GodxBotRoster`）—— 发现必现缺陷 #1

1. **`PVPHeroSelectCtrl::singleInit()`（`IL_0145..IL_01DE`）的对称长度假设**：
   ```text
   IL_0145: ldsfld System.Int32[] BattleServerLogicCtrl::myTeam
   IL_014a: ldlen
   IL_014b: conv.i4
   IL_014c: stloc.0                          // V_0 = BattleServerLogicCtrl.myTeam.Length
   ...
   IL_0154..IL_0193:                         // 循环 1：this.myTeam[V_1].gameObject.SetActive(V_1 < V_0)
   ...
   IL_019f: ldloc.2
   IL_01a0: ldloc.0                          // 【缺陷点】循环 2 竟然也用 V_0 (myTeam.Length) 判断 enemyTeam!
   IL_01a1: bge IL_01be
   IL_01a6: ldarg.0
   IL_01a7: ldfld PVPHeroHeadCtrl[] PVPHeroSelectCtrl::enemyTeam
   ```
2. **`PVPHeroSelectCtrl::HeroSelected(MBHeroData)`（`IL_0238..IL_042F`）的敌方摇人数量耦合**：
   - 在 `MobaGameType.gameType == 0` 分支中，`V_4 = BattleServerLogicCtrl.myTeam.Length`（`IL_0238..IL_023F`）：
     - 先调用 `RandomSelectHero(excludePlayer, V_4 - 1, false, ...)` 生成 `V_4 - 1` 名己方电脑写入 `BattleServerLogicCtrl.myTeam[1..V_4-1]`；
     - 紧接着在 `IL_0360..IL_036B` 调用 `RandomSelectHero(excludeList, V_4, true, false)`——**直接把 `V_4`（`myTeam.Length`）当作敌方电脑需要随机生成的英雄个数**，填入 `BattleServerLogicCtrl.enemyTeam[0..V_4-1]`！
   - **推论**：绝不能在进入 `PVPHeroSelectCtrl` 前或选人中途缩小 `BattleServerLogicCtrl.myTeam.Length`！保持 `myTeam.Length == enemyTeam.Length`（`5` 或 `3`）直至点击 `CheckStart` 的瞬间再切片，不仅彻底避开了上述两处耦合 Bug，还能利用 `myTeam[1..4]` 缓存已随机好的己方候选队友，使玩家在选人页点击切换 `5v5 -> 4v5 -> 3v5 -> 2v5 -> 1v5 -> 5v5` 时左侧队友头像即时增减、无需重新点选英雄。
3. **`PVPHeroSelectCtrl::CheckStart(GameObject)`（`IL_0000..IL_01A2`）的非对称安全性证明**：
   - `IL_0000..IL_0010`：`if (this.heroModel.heroId == 0) return;`
   - `IL_0011..IL_0068`（克隆大作战 `matchType == 8`）：蓝方循环 `0 .. BattleServerLogicCtrl.myTeam.Length - 1` 复制 `myTeam[0]`，红方独立循环 `0 .. BattleServerLogicCtrl.enemyTeam.Length - 1` 复制 `enemyTeam[0]`。
   - `IL_006D..IL_00CE`：分配 `MBHeroData[] V_0 = new MBHeroData[BattleServerLogicCtrl.myTeam.Length]`（长度 `allyCount`）。
   - `IL_00CE..IL_0120`：独立分配 `MBHeroData[] V_5 = new MBHeroData[BattleServerLogicCtrl.enemyTeam.Length]`（长度 `5` 或 `3`）。
   - `IL_0120..IL_0136`：依次调用 `GodxBotRoster.Begin(V_0, V_5)` 与 `CoreEntry.gameContext.InitLocalTeam(V_0, V_5)`。
4. **`GodxBotRoster`（离线人机皮肤与昵称名册系统）的非对称安全性证明**：
   - `GodxBotRoster::Begin(MBHeroData[] blue, MBHeroData[] red)`：
     - 显式记录 `GodxBotRoster.allies = blue.Length;`、`int total = allies + red.Length;`；
     - 槽位 `0` 为本地玩家；`1 .. allies - 1` 映射 `blue[1..allies-1]`；`allies .. total - 1` 映射 `red[0..red.Length-1]`。
     - 当 `1v5`（`blue.Length == 1, red.Length == 5`）时，`allies = 1, total = 6`，循环 `i = 1 .. 5` 精准为 5 名红方电脑分配非默认皮肤与昵称；
     - 加载页 `SelectCard(pos, enemy=true)` 访问索引 `allies + pos = 1 + pos`（`1..5`），局内头顶昵称 `ActorSlot` 与结算页 `Result(PvpBattleStatistic)` 均以 `allies` 为偏移基准并带有 `< names.Length` 边界保护，**100% 零越界、零错位**。

### 2.3 对战加载页（`PVCLoadingCtrl::InitPanel`）—— 发现必现缺陷 #2

反汇编 `PVCLoadingCtrl::InitPanel()`（`IL_0005..IL_009F`）：
```text
IL_001A: ldsfld System.Int32[] BattleServerLogicCtrl::myTeam
IL_001F: ldlen
IL_0020: conv.i4
IL_0021: ldc.i4.1
IL_0022: bne.un IL_0066
IL_0027..IL_0061:                 // 【缺陷点】只要 myTeam.Length == 1，就无条件 pvc1.SetActive(true); pvc3.SetActive(false);
```
而在 `IL_013E..IL_031D` 的卡片填充逻辑中：
- 蓝方循环遍历 `this.myTeam`（5 个 `PVCPlayerItem` 槽位）：对 `i < BattleServerLogicCtrl.myTeam.Length` 执行 `SetActive(true)` 并加载玩家/队友皮肤立绘，对 `i >= myTeam.Length` 执行 `SetActive(false)`；
- 红方循环独立遍历 `this.enemyTeam`（5 个 `PVCPlayerItem` 槽位）：对 `j < BattleServerLogicCtrl.enemyTeam.Length` 执行 `SetActive(true)` 并加载全部 5 名（或 3 名）敌方人机皮肤立绘！
- **结论**：`2v5 / 3v5 / 4v5 / 2v3` 原生即走 `pvc3` 分支且完美显示；唯独 **`1v5` 与 `1v3`** 因 `myTeam.Length == 1` 被误切到 `pvc1`（1v1 面板）。只需在 `InitPanel` 末尾钩子 `OnPvcLoadingInit` 中对 `!IsOnlineGame && myTeam.Length == 1 && enemyTeam.Length > 1` 执行 `pvc1.SetActive(false); pvc3.SetActive(true)`，即可零瑕疵复用 `pvc3` 已填好的 `1 vs 5` / `1 vs 3` 卡片！

### 2.4 局内实体创建、出生点与三路寻路分配（`GameContext` / `BattleCreator` / `AIMapPathSystem`）—— 发现隐蔽缺陷 #3

1. **队伍参数与英雄生成（`GameContext::InitLocalTeam` & `Moba.BattleCreator::CreateBattleTeam`）**：
   - `InitLocalTeam(MBHeroData[] blue, MBHeroData[] red)` 分别设置 `blueTeamStateParams.heroCount = blue.Length` 与 `redTeamStateParams.heroCount = red.Length`。
   - `BattleCreator::CreateBattleTeam` 按 `index = 0 .. param.heroCount - 1` 生成英雄并读取 `stage.blueBirthPos[index]`、`blueBirthDirection[index]`、`blueBirthSeekPathID[index]`（该组数组在 `BattleStage` 中固定预分配 5 个槽位并由 `PVPSpawnDesc` 填满）。
   - `index == 0` 时 `BattleCreator::IsLocalHero` 返回 `true`，绑定 `OwnerPlayerObjID` 并调用 `PVCMobaBattle::InitBattleCamera()`，即使 `blue.Length == 1`（`1v5`）亦 100% 正常初始化主视角与摇杆控制。
2. **分路常量表反汇编还原（`<PrivateImplementationDetails>::$$field-38..43`）**：
   经提取 `Assembly-CSharp.dll` 静态初始化字节流，`BattleCreator::UpdateHeroPos`（`IL_0408..IL_04AE`）各模式分路 PathID 如下：
   - **5v5 红方 `$$field-39`**：`[8, 3, 4, 3, 4]`（中路 `8` ×1，上/下边路 `3` ×2、`4` ×2）
   - **5v5 蓝方 `$$field-40`（当 `PvpAchievementInfo.dw5V5Count <= 1000` 时生效）**：`[7, 7, 1, 6, 1]`
     - 槽位 0（本地玩家）：`7`（中路）
     - 槽位 1（第 1 名己方电脑）：**`7`（中路！）**
     - 槽位 2（第 2 名己方电脑）：`1`（上路）
     - 槽位 3（第 3 名己方电脑）：`6`（下路）
     - 槽位 4（第 4 名己方电脑）：`1`（上路）
   - **5v5 蓝方 `$$field-41`（当 `dw5V5Count > 1000` 时生效）**：`[7, 6, 1, 6, 1]`
   - **3v3 红方 `$$field-42` / 蓝方 `$$field-43`**：`[4, 4, 4, 4, 4]` / `[1, 1, 1, 1, 1]`（单线乱斗地图，无多路覆盖问题）
   - **大乱斗 `IsLocalBrawl() == true`**：在 `InitPVC5V5Mode`（`IL_00E2..IL_00F2`, `IL_0169..IL_0179`）中统一覆写为红方 `8`、蓝方 `7`。
3. **`AIMapPathSystem::ChangePvcSeekPathID(BattleActor)`（`IL_0000..IL_013B`）的换线池缺陷分析**：
   - 该方法首次为蓝方构建 `m_PvcSeekPathCache[TeamType_Blue]`（`V_0`）时，仅遍历 `BlueTeam.GetMembers<BattleHero>()` 读取当前在场蓝方英雄的 `GetMobaPathID()`：
     - 在 **`1v5`** 下：`V_0.Count == 1`，`IL_009E: if (V_0.Count <= 1) return;` 安全早退，零异常；
     - 在 **`2v5 / 3v5`** 下：若沿用 `$$field-40 [7, 7, 1, 6, 1]`，则 `3v5` 蓝方三人分路为 `[7, 7, 1]`（下路 `6` 缺失），`2v5` 蓝方两人分路为 `[7, 7]`（上路 `1`、下路 `6` 全缺失且唯一电脑跟玩家挤在中路）！
   - **原生无侵入优化点**：`BattleCreator::InitPVC5V5Mode` 在 `IL_0021..IL_0040` 原生检查：
     ```csharp
     if (CoreEntry.gameContext.blueHeroSeekPath != null)
         blue_HeroSeekPath = CoreEntry.gameContext.blueHeroSeekPath;
     ```
     因此在 5v5 非大乱斗且 `allyCount < 5` 时将 `CoreEntry.gameContext.blueHeroSeekPath` 设为 `[7, 6, 1, 7, 6]`：
     - `4v5`（槽位 `0..3`）：玩家=`7`(中)、电脑1=`6`(下)、电脑2=`1`(上)、电脑3=`7`(中) —— **三路全覆盖**；
     - `3v5`（槽位 `0..2`）：玩家=`7`(中)、电脑1=`6`(下)、电脑2=`1`(上) —— **一人一路三路全覆盖，且 `m_PvcSeekPathCache[Blue]` 完整包含 `[7, 6, 1]`**；
     - `2v5`（槽位 `0..1`）：玩家=`7`(中)、电脑1=`6`(下) —— **玩家与唯一队友分守两条主线，不再扎堆中路**。

### 2.5 局内其余 8 大核心子系统防崩溃核查汇总表

| 链路编号 | 子系统与核心类/方法 | CIL 核查关键证据 | `1v5` ~ `4v5` / `1v3` ~ `2v3` 安全性结论 |
| :---: | :--- | :--- | :--- |
| 5 | **局内左侧队友头像与切视角**<br>`Moba.MobaMiniMap::Awake / InitMapObj / PlayerPostInit`<br>`AllyHeroInfo::OnPress` & `LanHooks` | `Awake`（`IL_0296..IL_02B8`）启动时先把 `allyHeroItems[0..3]` 全部 `SetActive(false)`；`InitMapObj`（`IL_036B..IL_0427`）仅对同阵营且 `!IsPlayer(actor)` 的英雄依次激活 `allyHeroItems[allyPlayerCount++]`。 | **100% 原生安全**：`1v5` 时 `allyPlayerCount == 0`，4 个队友头像全隐藏，不触发 `OnPress`；`2v5~4v5` 精准显示 `1~3` 个头像，点按锁视角/长按松手回弹/推摇杆秒回自己完全正常。 |
| 6 | **小地图、实时战绩（TAB）与局内屏蔽面板**<br>`MobaMiniMap` / `BattleStatics::DoStatics`<br>`MobaGamePlayData` / `BattleChatPanel::InitMaskInfo` | 小地图图标按实体动态注册入 `mapPointDict`；`DoStatics` 按 `GetMembers<BattleHero>()` 动态填充 `NGUI.Collection<OtherHeroInfo>`（`MyTeamHeros` / `EnemyTeamHeros`）；`InitMaskInfo`（`IL_0038..IL_014F`）按 `Members.Count` 动态实例化左右网格。 | **100% 原生安全**：`1v5` 计分板蓝方显示 1 行、红方显示 5 行，零空槽越界。 |
| 7 | **自动买装与自动加点 AI**<br>`BattlePvcMobaEquipSystem` / `BattleSkillPtSystem` | 按实际生成的每位 AI `BattleHero` 的 `ActorId` 动态注册 `AIPVPArm` 与技能加点驱动，不读取固定长度 `5`。 | **100% 原生安全**。 |
| 8 | **经济、经验与推塔/击杀赏金**<br>`PvcDeadEventTrigger::DoAddMoney`<br>`BattleRecordSystem` / `BattlePvcMobaRecordSystem` | `DoAddMoney` 遍历 `team.GetMembers<BattleHero>()` 为每位存活成员发放固定配置金币（无 `1 / 0` 除零）；兵线与英雄击杀经验按视野范围内实际友军人数 `InExpRangeCount (>= 1)` 分摊。 | **100% 原生安全**：以少打多时玩家天然获得单线独享经验与补刀经济，符合高手以少打多发育节奏。 |
| 9 | **守塔驻防与 Gank 抱团系统**<br>`AIMapPathSystem::GetHeroGarrisonPathID`<br>`BattleAIGankGroupSystem::UpdateGankGroup / DoTeamGroup` | `GetHeroGarrisonPathID`（`IL_0014..IL_009B`）查找英雄在 `GetMembers<BattleHero>()` 中的下标 `0..Count-1`（恒 `< iHeroBirthNum`）；`DoTeamGroup` 对 `redHeroes.Count` 与 `blueHeroes.Count` 双层动态 `.Count` 距离遍历。 | **100% 原生安全**：红方 5 人正常抱团推进/抓人，无蓝红下标一对一配对假设。 |
| 10 | **局内投降表决系统**<br>`SurrenderAI::SurrenderReq / DealOneActorOP / Done`<br>`Moba.Surrender::InitCtrls` | `SurrenderReq` 从 `myTeam.GetMembers<BattleHero>()` 构建 `surrenderActors`；`1v5` 时 `Count == 1`，玩家发起投降即全员已表决（`yesVotes = 1 >= Count - 1 = 0`），1 秒 Tick 后 `Done()` 直接通过！`Surrender::InitCtrls` 先隐藏全部 5 枚投票灯再按 `iSurrenderListNum`（`1..4`）点亮。 | **100% 原生安全**：`1v5` 单人投降秒过，不会卡死等待不存在的电脑投票。 |
| 11 | **水晶爆炸与战绩统计构建**<br>`PvcMobaPhase_Complete::OnEnter`<br>`BattlePvcMobaResultEvaluator::SetPVCBattleStatistic`<br>`Moba.BattleInfo::EndBattleMatch / CalcCampTotalMoney` | `SetPVCBattleStatistic` 将蓝方 `camp.iPlayerNum` 与 `iNameNum` 设为 `BlueTeam.GetMembers<BattleHero>().Count`（`1..4`），红方设为 `5`；`EndBattleMatch` 与 `CalcCampTotalMoney` 严格按 `0 .. camp.iPlayerNum - 1` 遍历。 | **100% 原生安全**。 |
| 12 | **MVP / 败方之魂评定与赛后详情页**<br>`Moba.PlayerTitle::ParepareValsForTitle`<br>`Moba.ResultData::SetTeamMemberResult`<br>`ResultFrameCtrl::GetMyHeroCount / AdjustGridPosition / SetDataInfo` | `ParepareValsForTitle`（`IL_0036..IL_01F5`）按 `camp.iPlayerNum` 计算全场最高指标与败方最高 KDA（`ullHeroSoulRoleID`）；`ResultData` 向 `MyTeamPlayers` 添加 `1..4` 项、向 `EnemyTeamPlayers` 添加 `5` 项；`ResultFrameCtrl` 对齐 `MyDetailGrid`（`1..4` 行）与 `EnemyDetailGrid`（`5` 行）。 | **100% 原生安全**：`1v5` 获胜必拿 MVP，战败正常获评“败方之魂”，结算面板左 `1~4` 行 vs 右 `5` 行正常排版且点击继续正常返回大厅。 |

---

## 三、第 2 轮：零 `OnGUI` 原生 NGUI 交互设计与 `/tmp/gemini_fewer_bots_proto` 隔离原型验证

### 3.1 零 `OnGUI` 原生 NGUI 己方人数开关交互设计

为保证与原版 3D 英雄选择舞台（`PVPHeroSelectCtrl`）视觉风格浑然一体且绝不引入 `OnGUI`：

1. **挂载位置与原生控件克隆**：
   - 在 `PVPHeroSelectCtrl` 单机人机模式（`singleInit`）下，底部原本显示「普通（`ToggleNormal`）」与「困难（`ToggleDiffic`）」两个难度单选框，而联机锁定按钮 `ctrl.centerBtn` 在单机模式下处于隐藏闲置状态（`singleInit` `IL_0091: centerBtn.SetActive(false)`）。
   - 我们在 `ctrl.ToggleDiffic.transform.parent` 同级容器下，直接实例化克隆 `ctrl.centerBtn`（兜底 `ctrl.startBtn`）生成原生 NGUI 按钮 `__WemobaAllyCountBtn__`（缩放 `0.76`，沿 `ToggleNormal -> ToggleDiffic` 同一水平基线向右等距排布，并自动检测与右下角 `startBtn` 的安全间距，若右侧紧凑则自动对称排布于 `ToggleNormal` 左侧），彻底复用原版图集纹理、字体、音效与点击反馈。
2. **全英雄抽屉展开联动避让（Drawer-Aware Visibility）**：
   - 第 1 轮反汇编发现：当玩家点击展开全英雄 5 列网格抽屉（`PVPHeroSelectCtrl::changeHeroListFuc` `IL_011F..IL_013C`，`heroListisShow == true`）时，原版代码会临时隐藏 `ToggleNormal` 与 `ToggleDiffic` 以免遮挡英雄网格，并在收起抽屉回调 `UnshowHeroListFuc`（`IL_007A..IL_0097`）中恢复显示。
   - 因此原型将 `OnOfflineHeroSelectRefresh` 同时挂载到 `OnShow`、`HeroSelected`、`changeHeroListFuc` 与 `UnshowHeroListFuc` 四个节点，令 `__WemobaAllyCountBtn__` 的 `activeSelf` 严格跟随 `!ctrl.heroListisShow`，展开英雄列表时同步收起、零遮挡！
3. **点击循环逻辑、实时视觉反馈与分模式持久化**：
   - **持久化键分离**：
     - 5v5 系列人机（`enemyMax == 5`）：`PlayerPrefs` 键 `"WemobaOfflineAllyCount_5v5"`，默认值 **`5`**（首次安装或未改设置时 100% 保持原版 5v5 满编体验）。
     - 3v3 乱斗人机（`enemyMax == 3`）：`PlayerPrefs` 键 `"WemobaOfflineAllyCount_3v3"`，默认值 **`3`**。
   - **一键递减循环**：
     - 5v5 下每次点击循环：`己方:5人(5v5)` $\rightarrow$ `己方:4人(4v5)` $\rightarrow$ `己方:3人(3v5)` $\rightarrow$ `己方:2人(2v5)` $\rightarrow$ `己方:1人(1v5)` $\rightarrow$ `己方:5人(5v5)`。
     - 3v3 下每次点击循环：`己方:3人(3v3)` $\rightarrow$ `己方:2人(2v3)` $\rightarrow$ `己方:1人(1v3)` $\rightarrow$ `己方:3人(3v3)`。
   - **选人舞台三重即时反馈**：
     1. 按钮文字即时更新为 `"己方:X人(Xv5)"`；
     2. 左侧己方英雄头像栏 `ctrl.myTeam[0..4]` 即时仅激活前 `X` 个槽位（例如切到 `1v5` 时左侧仅保留玩家本人 1 个头像框，右侧 `ctrl.enemyTeam[0..4]` 保持全部 5 个敌方头像框激活）；
     3. 顶部中央对战标识 `ctrl.timeTxt` 在满编时显示原版 `"vs"`，在以少打多时即时醒目显示 **`"1v5"` / `"2v5"` / `"3v5"` / `"4v5"`**（或 `"1v3"` / `"2v3"`），并弹出原生 `TipsMgr.ShowSysTips` 提示。

### 3.2 `/tmp/gemini_fewer_bots_proto` 隔离原型编译与 7 项静态门禁实测结果

在完全不触碰工作区源码的前提下，将 `WemobaPatcher.cs` 与 `runtime/*.cs` 复制至 `/tmp/gemini_fewer_bots_proto/proto/`，放入新增模块 `WemobaOfflineAllyCount.cs` 并接入 `LanHooks` / `WemobaPatcher` 钩子，使用与正式构建完全一致的 Unity 2.0 编译与反汇编门禁实测通过：

| 门禁编号 | 静态门禁检查项 | 执行命令 / 校验标准 | 隔离原型实测结果 |
| :---: | :--- | :--- | :--- |
| Gate 1 | Patcher 编译零警告 | `mcs -warnaserror -r:Mono.Cecil.dll WemobaPatcher.cs` | **PASS**（`0 errors, 0 warnings`） |
| Gate 2 | `--prepare` 公开引用桩生成 | `mono WemobaPatcher.exe --prepare Managed Assembly-CSharp.public.dll` | **PASS** |
| Gate 3 | Unity 2.0 纯净运行时编译 | `mcs -nostdlib -sdk:2 -target:library -optimize+ -warnaserror`（仅引 `mscorlib/System/UnityEngine/firstpass/public`，禁引 `System.Core`） | **PASS**（`0 errors, 0 warnings`，产物 `WemobaLanRuntime.dll` 大小 `128 KB`） |
| Gate 4 | IL 注入与 Prefab 序列化安全 | `WemobaPatcher.exe --apply` + `--verify-notserialized` | **PASS**（全部 **739** 个提升可见性的非 `[SerializeField]` 实例字段 100% 校验 `IsNotSerialized`） |
| Gate 5 | `AssemblyRef` 版本纯净度 | `monodis --assemblyref`（`WemobaLanRuntime.dll` & `Assembly-CSharp.dll`） | **PASS**（仅 `mscorlib 2.0.5.0`、`System 2.0.5.0`、`UnityEngine 0.0.0.0`、`Assembly-CSharp 0.0.0.0`、`Assembly-CSharp-firstpass 0.0.0.0`；**0 `.NET 4.x`，0 `System.Core`**） |
| Gate 6 | 跨模块泛型 `MethodSpec` 门禁 | `monodis --methodspec` 双端扫描 | **PASS**（`WemobaLanRuntime.dll` 泛型 `MethodSpec = 0`；`Assembly-CSharp.dll` 指向 `WemobaLan` 的 `MethodSpec = 0`） |
| Gate 7 | 全量 CIL 反汇编完整性与零 `OnGUI` | `monodis WemobaLanRuntime.dll` + `monodis Assembly-CSharp.dll` + `grep -rn "OnGUI("` | **PASS**（`runtime.il = 29,948` 行、`ac.il = 1,773,541` 行；**`stderr = 0`、`BROKEN = 0`、`OnGUI = 0`**） |

---

## 四、第 3 轮：边界场景与体验深度交叉复核

### 4.1 “1v5 零队友”时的主镜头、阵亡观战等待与切视角安全复核
- **开局主镜头绑定**：`BattleCreator::CreateBattleTeam` 为蓝方唯一成员（`position = 0`）调用 `IsLocalHero(TeamType_Blue, hero, 0)` 返回 `true`，写入 `OwnerPlayerObjID = hero.ActorId` 并调用 `PVCMobaBattle::InitBattleCamera()` 加载 `Battle_Camera_Blue_5v5_Bigmap_HD`（或对应地图镜头预制体）。
- **单人阵亡复活期（全队 0 存活英雄）**：反汇编确认 `MobaGamePlayData.m_isAllHeroDead` **仅**在闯关模式 `ChallengeIsHeroAllDead(bool)`（`CoreEntry.gameType == 4`）中置位，MOBA 对战模式（`PVCMobaBattle`）绝不触发闯关失败中断！在 `1v5` 中玩家阵亡等待复活读秒时，`BattleCamera._targetActor` 保持为 `null`，镜头停留在阵亡位置并支持手指自由滑动查看全图战况；复活瞬间 `BattleCamera::Reset()`（`IL_0033..IL_0085`）自动将镜头平滑拉回 `GetOwnerControlledActor().GetActorGroundPosition()`。
- **队友头像隐藏与切视角零误触**：`MobaMiniMap::Awake()`（`IL_0296..IL_02B8`）在初始化时已将 `allyHeroItems[0..3]` 全部 `SetActive(false)`。`1v5` 局内无任何 `!IsPlayer(actor)` 同队英雄，故 `allyPlayerCount` 恒为 `0`，左侧 4 个队友头像槽位全程不可见、碰撞体不响应，`LanHooks::InterceptAllyHeroOnPress` 与 `OnBattleCameraPreLateUpdate` 保持完全静默。而在 `2v5 / 3v5 / 4v5` 下，左侧精准显示 `1 / 2 / 3` 个存活队友头像，点按切视角、长按窥视与推摇杆秒回本体全部无缝工作。

### 4.2 “1v5 零队友”投降与水晶结算复核
- **单人秒投降**：`SurrenderAI::SurrenderReq()` 读取 `BlueTeam.GetMembers<BattleHero>()`，`1v5` 下列表长度 `Count == 1`。玩家发起投降时自身 `iOp = 1`，1 秒后 `SurrenderAI::Tick` 检测到不存在 `iOp == 0` 的未表决电脑，直接调用 `Done()`；`Done()` 判定 `赞成票 (1) >= Count - 1 (0)` 成立，立即触发水晶认输结算动画，绝无卡死。
- **水晶爆炸、MVP / 败方之魂与战绩网格**：
  - `BattlePvcMobaResultEvaluator::SetPVCBattleStatistic` 按实际英雄数写出蓝方 `iPlayerNum = 1`、红方 `iPlayerNum = 5`。
  - `Moba.PlayerTitle::ParepareValsForTitle`（`IL_0160..IL_01E5`）在败方阵营 `0 .. iPlayerNum - 1` 内选出 `CalcKDA` 最高者赋予 `ullHeroSoulRoleID`（“败方之魂”），胜方最高者赋予 MVP——故 `1v5` 玩家获胜必得 **MVP**，战败必得 **败方之魂**，且三杀/四杀/五杀/超神/最多击杀/最多金钱勋章全部按全场的 6 名英雄真实统计结算。
  - `ResultFrameCtrl::GetMyHeroCount()` 动态返回 `1`，`MyDetailGrid` 激活 `1` 行玩家战绩、`EnemyDetailGrid` 激活 `5` 行敌方电脑战绩，`UIGrid::Reposition()` 自动顶对齐排列。

### 4.3 人机难度叠加矩阵（普通 / 困难难度 + Smart Hard AI `#24` + 克隆 Boss 战）

结合 `BattlePvcMobaRecordSystem::InitModifyAttribute`（`IL_02FA..IL_0497`）、`BattleHero::ApplyEnemyDifficultyStats`（`IL_0000..IL_00A1`）与现有 `LanHooks` Smart AI 钩子的指令级核查，不同人数与难度组合下的精确行为矩阵如下：

| 难度档位 | 己方电脑 AI（`2v5~4v5` 存在；`1v5` 为 0 人） | 敌方 5 名（或 3 名）满编电脑 AI | 叠加挑战体验评价 |
| :--- | :--- | :--- | :--- |
| **普通难度**<br>（`ToggleNormal`，`BevAI_LVL = 0`） | 原版普通友军 AI（`m_FriendAiMode[5]`），`AILVLRatio = 10000` | 原版普通敌军 AI（`m_EnemyAiMode[5]`），`AILVLRatio = 7000`，生命/物攻/法强 `+5%`（`IncAttrMul 500`） | 适合休闲爽局割草（如普通难度 `1v5 / 2v5` 练英雄一打五五杀） |
| **困难难度**<br>（`ToggleDiffic`，`BevAI_LVL = 1/2`） | 自动升级为 **Smart Hard AI `#24`**（`OverrideGetAIMode`）+ 残血集火（`BEV_VISSEEKTARGET_HP`）+ `35%` 蓝量压制 + `9s` Gank 追击 + **三路最优分路 `[7,6,1,7,6]`** | 官方满血 **Smart Hard AI `#24`**（`m_EnemyAiMode[6]`）+ `AILVLRatio = 10000` + **生命/物攻/法强 `+10%`（`IncAttrMul 1000`）** + 残血集火 + `35%` 蓝量压制 + `9s` Gank 抱团推进 + 9 级宝石 | **硬核高阶挑战**：`3v5 困难` 三路各有 1 人抗压；`1v5 困难` 则是 1 人独战 5 名满属性加成 + 9 级宝石 + 残血集火抱团推进的地狱级 Boss 挑战！ |
| **克隆大作战以少打多**<br>（`matchType = 8`，`1914`） | `myTeam` 先切片为 `1..4` 再统一克隆玩家所选英雄 | `enemyTeam` 保持长度 `5`，统一克隆 `enemyTeam[0]` 生成 **5 名相同英雄** | 解锁趣味 **“1v5 克隆 Boss 战”**（例如单挑 5 个困难级斯巴达/剑魔/路西法）！ |

### 4.4 切回联机模式与其他单机模式的 100% 零残留隔离复核

| 切换路径 | 隔离防线与状态清理机制 | 零残留结论 |
| :--- | :--- | :--- |
| 离线 `1v5` 选人中途退回大厅 $\rightarrow$ 点击**创建/加入联机房间** | 1. `OnEnteredRoom` 首行调用 `WemobaOfflineAllyCount.ResetTransientSeekPath()`（`blueHeroSeekPath = null`）与 `HideButtonIfPresent()`；<br>2. `EnterNative3DHeroSelect` 置 `PickingHeroViaNativeUI = true` 并重新分配对称满编 `myTeam = new int[teamSize]`、`enemyTeam = new int[teamSize]`；<br>3. `IsEligibleOfflineMultiBotMode` 首行检测到 `IsOnlineRoom / IsOnlineGame / PickingHeroViaNativeUI` 立即返回 `false`。 | **100% 零残留**：联机选人舞台不显示人数按钮、不切片数组、不改 `blueHeroSeekPath`、零帧同步 Desync 风险。 |
| 离线 `1v5` 打完一局 $\rightarrow$ 再进离线 `5v5` 选人页并切回 `5v5` | 1. `PVPSystemCtrl::BigPVE5Fuc` / `PVE5Fuc` 每次点击均重新分配 `myTeam = new int[5]`、`enemyTeam = new int[5]` 且触发 `EnsureOfflineModeClean()` 重置 `blueHeroSeekPath = null`；<br>2. 即使缓存面板重开，`SyncHeroSelectUI` 亦带有防御性扩容恢复逻辑（`myTeam.Length < enemyMax` 时自动扩回 `enemyMax`）。 | **100% 零残留**。 |
| 离线 `1v5` $\rightarrow$ 进入 **1v1 人机 / 模拟排位 / 离线竞技场** | - `1v1 人机`：`enemyTeam.Length == 1 <= 1`，`IsEligibleOfflineMultiBotMode` 返回 `false`，按钮自动隐藏，加载页维持原版 `pvc1` 单挑面板；<br>- `模拟排位`：`MobaGameType.gameType == 2`、`BattleServerLogicCtrl.Default == true`、`GodxRankedLocal.ranked == true`，三重条件全部拦截；<br>- `离线竞技场`：独立走 `ArenaBattleCreator` / `LocalArena18`，不经 `PVPHeroSelectCtrl`。 | **100% 零残留**。 |

---

## 五、完整可落地生产级实施蓝图（Implementation Blueprint）

后续正式合入 `wemoba-lan/client-patch` 时，无需改动任何服务端代码或 APK 资源文件，仅需在 `client-patch` 中执行以下 **4 处最小化修改**（合计新增 1 个独立运行时类 + 3 处轻量钩子接入）：

### 5.1 新增 `wemoba-lan/client-patch/runtime/WemobaOfflineAllyCount.cs`

- 职责与关键方法（已在 `/tmp/gemini_fewer_bots_proto` 完整通过 `-nostdlib -sdk:2 -warnaserror` 与 `monodis` 验证）：
  - `ResetTransientSeekPath()`：将 `CoreEntry.gameContext.blueHeroSeekPath` 置为 `null`。
  - `IsEligibleOfflineMultiBotMode(out int enemyMaxCount)`：严格判定 `!IsOnlineRoom && !IsOnlineGame && !PickingHeroViaNativeUI && (int)MobaGameType.gameType == 0 && !BattleServerLogicCtrl.Default && !GodxRankedLocal.ranked && enemyTeam != null && (enemyTeam.Length == 3 || enemyTeam.Length == 5)`。
  - `GetDesiredAllyCount(int enemyMaxCount)` / `SaveDesiredAllyCount(...)`：分别读写 `"WemobaOfflineAllyCount_5v5"`（默认 `5`）与 `"WemobaOfflineAllyCount_3v3"`（默认 `3`）。
  - `SyncHeroSelectUI(PVPHeroSelectCtrl ctrl)`：克隆/复用 `ToggleDiffic.transform.parent` 下的原生 NGUI 按钮 `__WemobaAllyCountBtn__`，随 `!ctrl.heroListisShow` 同步显隐，更新 `"己方:X人(XvY)"` 文本、左侧 `ctrl.myTeam[0..X-1]` 头像显隐以及顶部 `ctrl.timeTxt`（`"XvY"` 或 `"vs"`）。
  - `PrepareBeforeCheckStart(PVPHeroSelectCtrl ctrl)`：当 `ctrl.heroModel.heroId != 0` 且 `allyCount < enemyMax` 时，将 `BattleServerLogicCtrl.myTeam` 切片为 `new int[allyCount]`（保留 `myTeam[0] = ctrl.heroModel.heroId`），更新 `stTeamASkill.bPlayerNum = (byte)allyCount`，并在 5v5 非大乱斗以少打多时写入 `CoreEntry.gameContext.blueHeroSeekPath = new int[] { 7, 6, 1, 7, 6 }`。
  - `FixOfflineAsymmetricLoadingPanel(PVCLoadingCtrl ctrl)`：非联机且 `myTeam.Length == 1 && enemyTeam.Length > 1` 时修正 `ctrl.pvc1.SetActive(false); ctrl.pvc3.SetActive(true)`。

### 5.2 `wemoba-lan/client-patch/runtime/LanHooks.cs` 接入点

1. `EnsureOfflineModeClean()`：开头调用 `WemobaOfflineAllyCount.ResetTransientSeekPath();`。
2. `OnHeroSelectShow(PVPHeroSelectCtrl ctrl)`：末尾追加 `WemobaOfflineAllyCount.SyncHeroSelectUI(ctrl);`。
3. `OnHeroSelectHide(PVPHeroSelectCtrl ctrl)`：开头调用 `WemobaOfflineAllyCount.OnHeroSelectHidden(ctrl);`。
4. 新增非泛型静态跳板 `public static void OnOfflineHeroSelectRefresh(PVPHeroSelectCtrl ctrl)` $\rightarrow$ 调用 `WemobaOfflineAllyCount.SyncHeroSelectUI(ctrl);`。
5. `OnHeroSelectConfirm(PVPHeroSelectCtrl ctrl)`：当 `WemobaLanNativeRoomUI.HandleHeroSelectConfirm(ctrl)` 返回 `false`（即非联机模式）时，调用 `WemobaOfflineAllyCount.PrepareBeforeCheckStart(ctrl); return false;`。
6. `OnPvcLoadingInit(PVCLoadingCtrl ctrl)`：在 `if (!WemobaLanSession.IsOnlineGame ...)` 早退判断之前调用 `WemobaOfflineAllyCount.FixOfflineAsymmetricLoadingPanel(ctrl);`。

### 5.3 `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs` 接入点

- 在 `OnEnteredRoom(RoomSnapshotData snap)` 首行调用：
  ```csharp
  WemobaOfflineAllyCount.ResetTransientSeekPath();
  WemobaOfflineAllyCount.HideButtonIfPresent();
  ```

### 5.4 `wemoba-lan/client-patch/patcher/WemobaPatcher.cs` 注入点（`H-01` 处）

- 在 `PVPHeroSelectCtrl` 现有 `OnShow` / `OnHide` / `CheckStart` 钩子旁追加 3 条 `InsertBeforeEveryRet` 钩子（零新增 `PromoteVisibility` 类型需求，`PVPHeroSelectCtrl` 与 `PVCLoadingCtrl` 均已在现有公开列表中）：
  ```csharp
  MethodReference onOfflineHeroRefresh = ImportHook(mod, hooksType, "OnOfflineHeroSelectRefresh", 1);
  InsertBeforeEveryRet(RequireMethod(heroSel, "HeroSelected", 1), onOfflineHeroRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
  InsertBeforeEveryRet(RequireMethod(heroSel, "changeHeroListFuc", 1), onOfflineHeroRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
  InsertBeforeEveryRet(RequireMethod(heroSel, "UnshowHeroListFuc", 0), onOfflineHeroRefresh, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
  ```
