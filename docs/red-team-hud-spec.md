# 红方阵营 HUD 血条 / 小地图 / 头像栏与记分板只读逆向规格（red-team-hud-spec）

> **约束说明**：本文档基于 `game-adventure-v55-merged-a16.apk`（`Assembly-CSharp.dll` 反汇编 IL，下称 `ac.il`，共 1,773,911 行）与当前 `wemoba-lan/client-patch/runtime/` 源码只读分析得出，未修改任何 `client-patch/` 源码。

## 1. 关键枚举与核心判定来源

| 符号 | 定义 / 值 | `ac.il` 行号 |
| --- | --- | --- |
| `Moba.BattleTeamType` | `TeamType_Red = 0`, `TeamType_Blue = 1` | `L1349931` |
| `BloodColor` | `Ally = 0`, `Enemy = 1` | `L1034823–L1034830` |
| `MAMI.GameUIUtil::isMyTeamType(BattleTeamType)` | `teamType == CoreEntry.gameContext.battleTeamType` | `L1625887–L1625902` |
| `MAMI.GameUIUtil::isMyTeam(BattleTeamType)` | `battleTeamType == CoreEntry.gameContext.battleTeamType` | `L1625840–L1625850` |
| `MAMI.GameUIUtil::isMyTeam(ActorInfo)` | `actor.battleActor.get_Team().m_TeamType == CoreEntry.gameContext.battleTeamType` | `L1625854–L1625883` |
| `MAMI.GameUIUtil::isPlayer(ActorInfo)` | `GetOwnerControlledActor()` 非空时调 `BattleUitls::isPlayer`，否则比对 `gameContext.OwnerPlayerObjID == actor.ActorId` | `L1625800–L1625836` |
| `BattlePlayerManager::GetControlTeamType()` | 外部调用者为 0；UI 层几乎全部读 `CoreEntry.gameContext.battleTeamType` | `L1414815` |

## 2. 根因定位：`CoreEntry.gameContext.battleTeamType` 被入口逻辑硬编码覆写为 `TeamType_Blue (1)`

`WemobaLanSession.HandleMatchInit`（`runtime/WemobaLanSession.cs:970`）在切场景前已正确设置：

```csharp
ctx.battleTeamType = (MyTeam == 1) ? BattleTeamType.TeamType_Blue : BattleTeamType.TeamType_Red;
```

但在全量检索 `stfld valuetype Moba.BattleTeamType MAMI.GameContext::battleTeamType`（共 17 处）时，以下战斗入口方法**无条件硬编码写入 `ldc.i4.1`（`TeamType_Blue`）**：

| 类与方法 | `ac.il` 行号 | 写入值 |
| --- | --- | --- |
| `ArenaBattleCreator::BeginCreateBattle` | `L1297074–L1297076` | `ldc.i4.1` (`TeamType_Blue`) |
| `ArenaBattleEnter::OnBattlePreCreated` | `L1416987–L1416989` | `ldc.i4.1` (`TeamType_Blue`) |
| `LocalBattleTest::OnBattlePreCreated` | `L1417964–L1417966` | `ldc.i4.1` (`TeamType_Blue`) |
| `GuideBattleEnter::OnBattlePreCreated` | `L1417631` | `ldc.i4.1` (`TeamType_Blue`) |
| `ObBattleEnter::OnBattlePreCreated` | `L1399183` | `ldc.i4.1` (`TeamType_Blue`) |
| `ReplayBattleEnter::OnBattlePreCreated` | `L1419644` | `ldc.i4.1` (`TeamType_Blue`) |

注：`PvpBattleTest::OnBattlePreCreated`（`L1418918–L1418927`）本身只调用 `BuildTestDogfaceSpawnData`，不修改 `battleTeamType`。`WemobaPatcher.cs` 当前未 hook 任何 `OnBattlePreCreated` 或 `ArenaBattleCreator::BeginCreateBattle`。

**时序错位链路**：
1. `WemobaLanSession.HandleMatchInit` 写入 `battleTeamType = TeamType_Red (0)`，随即 `ChangeScene(5, "MobaEntry", ...)`。
2. 场景初始化阶段，若经过上述硬编码入口，`battleTeamType` 被覆写成 `1 (TeamType_Blue)`。
3. 战斗对象、`HUDRoot::initTopheadComponent`（血条预制体）、`MiniMapPoint`（小地图图标）在错误阵营视角下完成一次性实例化。
4. `WemobaLanLockstepDriver.Start()`（`runtime/WemobaLanLockstepDriver.cs:146`）在对象全部创建后才把 `CoreEntry.gameContext.battleTeamType` 改回 `myTeamType (0)`，并只对 `myControlledActor` 单独调用了 `headInfo.ChangePVCBloodDisp(true)`（第 153 行）。

## 3. 真机现象逐项核对

### 3.1 红方队友英雄显示红色敌方血条
- `HUDRoot::initTopheadComponent(ActorInfo)`（`ac.il:L1037993–L1038065`）在 `IL_001d` 调用 `GameUIUtil::isMyTeamType(actorInfo.battleActor.get_Team().m_TeamType)`，红方（`0`）对比被覆写的 `battleTeamType (1)` 得到 `false`，传入 `BloodColor.Enemy (1)` 给 `UnitHeadInfo::AttachToActor`（`ac.il:L1058825`）。
- `HUDResPool::CreatRes_HPBar`（`ac.il:L1034555–L1034609`）→ `HUDRoot::GetHeroHPBar`（`ac.il:L1036976–L1037084`）对 `BloodColor.Enemy (1)` 且 `ActorType == 0`（英雄）分配 `enemyTeamTopheadHPBar`（红条）。
- `UnitHeadInfo::ApplyBloodColor`（`ac.il:L1059446–L1059502`）在非 PVE 模式下：
  - `GameUIUtil::isPlayer(actorInfo)` 为真时调 `ChangePVCBloodDisp(true)`（覆盖 `"xuetiao"`，前景 `"s_e_hp3_1"`，绿条，`ac.il:L1060295–L1060336`）。
  - `ActorType == 0 && bloodColor == BloodColor.Ally (0)` 时调 `ChangePVCBloodDisp(false)`（覆盖 `"lanse"`，前景 `"s_e_hp6_1"`，蓝条）。
- 因此：红方队友因 `bloodColor == Enemy` 既未拿到友方预制体，也未切蓝条；只有本机英雄因 `WemobaLanLockstepDriver.Start()` 补调 `ChangePVCBloodDisp(true)` 变成绿条。
- **关于红方基地水晶绿条**：`HUDRoot::GetHeroHPBar`（`ac.il:L1037020–L1037083`）对 `ActorType` 为 `4 / 5 / 6` 均按 `BloodColor` 选择 `myTeamTopheadHPBarMiddle`（`Ally`）或 `enemyTeamTopheadHPBarMiddle`（`Enemy`），未见水晶特判。在修复 `battleTeamType` 覆写并统一重刷后需复测水晶颜色以确认是否仅由创建时序差异引起。

### 3.2 左上角小地图红蓝塔图标反转
- `MiniMapPoint`（`ac.il:L1623815–L1623975`）初始化时依赖 `GameUIUtil::isMyTeam(ActorInfo)`：
  - 兵营（`IsDogfaceCamp`，`L1623843`）：`true` → `"bingying01"`（友方），`false` → `"bingying02"`（敌方）。
  - 防御塔（`ActorType == 5`，`L1623881`）：`true` → `icon = "fangyuta01"`, `border = "fangyuta02"`（友方）；`false` → `icon = "fangyuta03"`, `border = "fangyuta04"`（敌方）。
  - 英雄（`ActorType == 0`，`L1623949–L1623975`）：`isMyTeam && isPlayer` → `"txk01"`；`isMyTeam && !isPlayer` → `"txk03"`；`!isMyTeam` → `"txk02"`。
- 由于实例化时 `battleTeamType == 1 (Blue)`，红方塔/兵营/队友全部落入 `!isMyTeam`（敌方红），蓝方塔落入 `isMyTeam`（友方蓝）。

### 3.3 左侧队友头像栏与顶部击杀记分板
- **左侧队友头像栏（含血条刷新）**：以下方法均**动态读取 `CoreEntry.gameContext.battleTeamType`** 与 `actorInfo.battleActor.get_Team().m_TeamType` 比较：
  - `GamePlayArena::PlayerPostInit`（`ac.il:L1609425`）
  - `GamePlayArena::InitMapObj`（`ac.il:L1609744`）
  - `GamePlayArena::RefreshBlood`（`ac.il:L1610076`）
  只要 `battleTeamType` 在场景加载到 `PlayerPostInit` / `InitMapObj` 全程保持正确，左侧队友头像栏即可跟随本地队伍。
- **顶部击杀记分板**：`GamePlay` 注册 `"MyScorePopupEfx"` → `UpdateMyTeamScore()` 与 `"EnemyScorePopupEfx"` → `UpdateEnemyTeamScore()`（`ac.il:L1599587–L1599594`, `L1600299–L1600397`），这两个方法仅播放 `myTeamScore` / `enemyTeamScore` 上的 `UITweener` 动画，具体数值由上游 `UpdateMyScore` / `UpdateEnemyScore`（`ac.il:L1631883`, `L1631890–L1631954`）驱动。修复 `battleTeamType` 覆写后需在真机确认红方击杀是否归入己方左侧比分。

## 4. 最小修复方案（供实现 Agent 参考，本次未改动源码）

1. **`WemobaPatcher.cs` + `LanHooks.cs`（源头止血，推荐）**：
   - 新增非泛型静态方法 `LanHooks.ResolveLocalBattleTeamType(BattleTeamType fallback)`：在 `WemobaLanSession.IsOnlineGame` 为真时返回 `(WemobaLanSession.MyTeam == 1) ? BattleTeamType.TeamType_Blue : BattleTeamType.TeamType_Red`，否则返回 `fallback`。
   - 将以下 3 处 `ldc.i4.1; stfld MAMI.GameContext::battleTeamType` 改为经由 `LanHooks.ResolveLocalBattleTeamType(BattleTeamType.TeamType_Blue)` 写入：
     - `ArenaBattleCreator::BeginCreateBattle`（`ac.il:L1297074–L1297076`）
     - `ArenaBattleEnter::OnBattlePreCreated`（`ac.il:L1416987–L1416989`）
     - `LocalBattleTest::OnBattlePreCreated`（`ac.il:L1417964–L1417966`）
   - 这样可确保在**任何角色、血条、小地图点实例化之前**，`CoreEntry.gameContext.battleTeamType` 始终与 `WemobaLanSession.MyTeam` 一致。

2. **`WemobaLanLockstepDriver.Start()`（防御性兜底）**：
   - 保留 `CoreEntry.gameContext.battleTeamType = myTeamType;`（`L146`）与 `mBattle.PlayerManager.SetControlTeamType(myTeamType);`（`L141`）。
   - 在 `Messenger.Broadcast<ActorInfo>("PlayerPostInit", myControlledActor.actorInfo);` 前确认 `battleTeamType` 已正确写入。
   - 若担心极端情况下某预制体在早期被误创建，可在 `Start()` 末尾遍历 `mBattle.BlueTeam` / `mBattle.RedTeam` 所有非空 `actor.actorInfo.headInfo`，若 `headInfo.bloodColor` 与 `GameUIUtil::isMyTeamType(actor.Team.m_TeamType)` 不符则重新 `AttachToActor`（并保留本机 `ChangePVCBloodDisp(true)` / 队友 `ChangePVCBloodDisp(false)`）。
   - 同理对小地图 `MobaMiniMap` 下的 `MiniMapPoint`，在源头 patch 生效后无需额外重刷；仅在源头无法覆盖时作为备选。

3. **真机验收清单（红方视角）**：
   - 泉水内红方队友英雄血条为**蓝条**（友方），本机英雄为**绿条**，蓝方敌军英雄为**红条**。
   - 红方防御塔、兵营与基地水晶血条与小地图图标均为**友方色**（`bingying01` / `fangyuta01` / `fangyuta02`）；蓝方塔为**敌方色**（`bingying02` / `fangyuta03` / `fangyuta04`）。
   - 左侧队友头像栏显示红方 4 名队友（含血条/死亡同步），顶部击杀记分板己方/敌方归属正确。
