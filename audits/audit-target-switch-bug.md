# 局内「切敌 / 选敌 / 锁敌」异常切换根因审计报告

- **审计对象**: `game-adventure-v55-merged-a16.apk` (`Assembly-CSharp.dll`) + `wemoba-lan/client-patch/` (`WemobaLanLockstepDriver.cs`, `WemobaPatcher.cs`, `LanHooks.cs`)
- **报告症状**（5v5 无限火力联机实测）: 点击右下角「英雄」/「小怪」切敌锁敌按钮时，会错误切换到：
  1. 自家队友
  2. 小兵（含误锁）
  3. 已经死亡的敌方英雄
- **审计性质**: 严格只读排查（未修改任何 `.cs` / `.ts` / `build.sh` / `.apk` 文件）。

## 一、核心结论

1. **蓝红双阵营映射本身没有反转**：
   - `Assembly-CSharp.dll` 中 `Moba.BattleTeamType` 枚举为：`InValid = -1`、`TeamType_Red = 0`、`TeamType_Blue = 1`、`TeamType_White = 2`。
   - `LanHooks.ResolveLocalBattleTeamType` 与 `LanHooks.IsLocalHeroOverride` 均为 `MyTeam == 1 -> TeamType_Blue (1)`、否则 `TeamType_Red (0)`，与原生枚举完全一致。
   - `WemobaPatcher.ApplyFeatureGSmartAiAndOnlineDeterminism` 与 `LanHooks.OverrideGetAIMode` / `OverrideAIVisualSeekMode` 均严格限定 `ActorType == 0`，且未修改 `HandleLock`、`HandlePick`、`CreateLockInput`、`ClickSelectEnemyBtn`。
2. **三个异常症状的 100% 实锤根因**分布在联机同步补丁 `WemobaLanLockstepDriver.cs` 与原生 `Assembly-CSharp.dll` 目标设置链路的两处**防御真空**：
   - **根因 A（直接触发源 — `WemobaLanLockstepDriver.cs:478-510`）**: `TryAppendUnsyncedLocalAimPick` 仅检查 `aim == null || aim.IsInvalid || aim.ActorId <= 0 || aim.ActorId == myActor.ActorId`，**缺失三道过滤**：未过滤**已死亡目标**（`IsDead()` / `attrib.bIsDead`）、未过滤**同阵营队友**（`myActor.Team.m_TeamType == aim.Team.m_TeamType`）、未过滤**不可选中目标**（`!aim.CanBeSelect(myActor)`）。该函数会在每次点击锁敌按钮（`Mediator::CreateLockInput` -> `ControllerFramTick()`）以及每次 `cmd_id = 4 (PlaySkill)` 前主动把当前本地 `myActor.curAim` 作为 `cmd_id = 7 (Pick)` 广播给全端。
   - **根因 B（放大器 — `Moba.BattleInputHander::HandlePick` & `Moba.BattleActorPicker::SetTarget`）**:
     - `HandlePick`（`IL_0000..IL_007C`）收到延迟或过时的 `cmd_id = 7 (Pick)` 后，仅校验 `controlled.ActorId == args.actorID` 与 `target != null`，**未校验** `IsInvalid`、`IsDead`、`Team` 阵营关系。
     - `SetTarget`（`IL_0000..IL_01C0`）仅校验释放者是否死亡（`self.actorInfo.IsDead()`）以及目标的 `CanBeSelect(null)` 与 `IsInStory()`，**完全未校验目标是否已死亡**（`targetActor.IsDead()` / `attrib.bIsDead`），**也未拒绝同阵营目标**（甚至在 `IL_0109..IL_0121` 专门根据 `self.Team.IsActorInTeam(targetActor)` 选择 `HaloType = 2` 友方光环继续锁上！）。
   - **根因 C（小兵/非英雄误锁 — `ConvertActorType2TargetType` 与 `HandleLock` 链路）**:
     - `BattleActorPicker::ConvertActorType2TargetType(int)` 的 `switch` 跳转表将：`0 (Hero), 3 (Boss), 11 (Cloner), 12 (Copyer)` 归为 `TST_HERO (1)`；`1 (Dogface), 2 (Monster), 4 (Building), 5 (Tower), 6 (Base), 13 (SyncSummon), 16 (Summone)` 归为 `TST_DOG_FACE (2)`；`7/8/9/10/14/15/17` 归为 `TST_ALL (0)`。
     - 当 `myActor.curAim` 曾被切到小兵或普攻自动锁定小兵后，若玩家未成功切回有效敌方英雄就触发 `PlaySkill` 或 `ControllerFramTick()`，`TryAppendUnsyncedLocalAimPick` 会把小兵 `ActorId` 通过 `cmd_id = 7` 强制同步到全端并写入 `AIActorAIVisual.LockTarget(..., LOCK_OUTVISUAL=3, ...)`，导致后续切敌/攻击被小兵锁死。

## 二、关键 IL 与源码证据

### 1. `Mediator::CreateLockInput`（原生，触发点）
- `UpDownLock::OnHeroBtn` / `BtnLockHandle::OnHeroLock` -> `Mediator::CreateLockInput(LockType.LockHero = 1)`
- `UpDownLock::OnDogfaceBtn` / `BtnLockHandle::OnDogfaceLock` -> `Mediator::CreateLockInput(LockType.LockDogFace = 2)`
- `CreateLockInput` 关键指令：
  - `IL_004D`: `call void Moba.BattleInputHander::HandleLock(Battle, BattleInput)`（**本地立即执行**，直接改写本地 `curAim`）
  - `IL_0057`: `callvirt void Moba.BattleDriver::ControllerFramTick()`（触发 `WemobaLanLockstepDriver.CaptureAndSendLocalInputs(true)`）

### 2. `WemobaLanLockstepDriver::TryAppendUnsyncedLocalAimPick`（`runtime/WemobaLanLockstepDriver.cs:478-510`）
```csharp
BattleActor aim = myActor.curAim;
if (aim == null || aim.IsInvalid || aim.ActorId <= 0 || aim.ActorId == myActor.ActorId)
{
    _lastSyncedAimActorId = 0;
    return;
}
```
- 无 `aim.actorInfo.IsDead()` / `aim.actorInfo.attrib.bIsDead` 校验。
- 无 `myActor.Team` 与 `aim.Team` 同阵营校验。
- 无 `aim.CanBeSelect(myActor)` 校验。
- 在 `CaptureAndSendLocalInputs` 的两个位置调用：第 587 行（`cmd_id == 4` PlaySkill 前）与第 608 行（`fromUiControllerTick && _outgoingBatch.Count == 0`）。

### 3. `Moba.BattleInputHander::HandlePick`（原生 `IL_0000..IL_007C`）
- `IL_003A..IL_0040`: 仅拦截 `controlled.ActorId == args.actorID`。
- `IL_005E..IL_0065`: `target = battle.ActorManager.GetActorById(args.actorID)`，仅判空。
- `IL_0077`: 直接调用 `BattleActorPicker::SetTarget(controlled, target.actorInfo, true)`，**无死亡、无失效、无同阵营拦截**。

### 4. `Moba.BattleActorPicker::SetTarget`（原生 `IL_0000..IL_01C0`）
- `IL_0049..IL_005F`: 仅检查 `self.actorInfo.IsDead()`，**不检查 `targetActor.IsDead()`**。
- `IL_0060..IL_008C`: 检查 `targetActor.battleActor.CanBeSelect(null)` 与 `IsInStory()`。
- `IL_0109..IL_0121`: 调用 `self.Team.IsActorInTeam(targetActor)`，命中时**不是 return**，而是把光环设为 `HaloType = 2`（友方光环）并继续执行 `curAim = targetActor.battleActor` 与 `Messenger.Broadcast("SelectTarget", ...)`。

### 5. `Moba.BattleActorPicker::ResetTargetList` 与 `MapQuadTreeMgr::GetRangeActors`（原生）
- `ResetTargetList`（`IL_016A..IL_018E`）调用 `quadTree.GetRangeActors(ref __list, self.pos, visualRange, self.Team.m_TeamType, 2)`。
- `MapQuadTreeMgr::GetRangeActors`（`teamTag == 2`）会剔除 `myTeamType == actor.Team.m_TeamType` 的同阵营单位。
- `ResetTargetList` 在 `IL_0063` 与 `IL_01C2` 检查 `attrib.bIsDead`。
- 因此，**单次本地 `NormalAttackLockEnemy` 本身会过滤同阵营与死亡目标**；异常状态是在**状态跨帧保留 / `cmd_id = 7 (Pick)` 同步与回放 / `HandlePick` -> `SetTarget` 绕过 `ResetTargetList`** 时产生的。

### 6. 蓝红双阵营核查表
| 检查项 | 蓝方 (`MyTeam == 1`) | 红方 (`MyTeam == 2`) | 结论 |
|---|---|---|---|
| `BattleTeamType` 映射 | `TeamType_Blue = 1` | `TeamType_Red = 0` | 正确，无反转 |
| `LanHooks.IsLocalHeroOverride` | `expectedTeamType = 1` | `expectedTeamType = 0` | 正确，无反转 |
| `MapQuadTreeMgr::GetRangeActors(teamTag=2)` | 过滤 `TeamType_Blue` | 过滤 `TeamType_Red` | 正确 |
| `TryAppendUnsyncedLocalAimPick` 阵营/死亡过滤 | 缺失 | 缺失 | **双阵营共同受影响** |
| `HandlePick` / `SetTarget` 阵营/死亡过滤 | 缺失 | 缺失 | **双阵营共同受影响** |

## 三、最小修复方案（供后续实现参考，本次未改代码）

### 修复 1：`WemobaLanLockstepDriver.cs` — `TryAppendUnsyncedLocalAimPick` 补齐三道硬过滤
在 `if (aim == null || aim.IsInvalid || aim.ActorId <= 0 || aim.ActorId == myActor.ActorId)` 后补充：
```csharp
if (aim.actorInfo == null || aim.actorInfo.IsDead() ||
    (aim.actorInfo.attrib != null && aim.actorInfo.attrib.bIsDead))
{
    _lastSyncedAimActorId = 0;
    return;
}
if (myActor.Team != null && aim.Team != null &&
    myActor.Team.m_TeamType == aim.Team.m_TeamType)
{
    _lastSyncedAimActorId = 0;
    return;
}
if (!aim.CanBeSelect(myActor))
{
    _lastSyncedAimActorId = 0;
    return;
}
```
同时在 `CaptureAndSendLocalInputs`（第 485 行附近）清理本地残留 `curAim` 时同步判断 `IsDead()` 与同阵营，防止本地按钮/普攻继续复用死人或队友。

### 修复 2：`LanHooks.cs` + `WemobaPatcher.cs` — 拦截 `BattleInputHander::HandlePick`（权威帧兜底）
在 `LanHooks.cs` 新增非泛型静态方法：
```csharp
public static bool ShouldRejectPickTarget(BattleActor self, BattleActor target)
{
    if (self == null || target == null || self.IsInvalid || target.IsInvalid)
    {
        return true;
    }
    if (self.ActorId == target.ActorId)
    {
        return true;
    }
    if (target.actorInfo == null || target.actorInfo.IsDead() ||
        (target.actorInfo.attrib != null && target.actorInfo.attrib.bIsDead))
    {
        return true;
    }
    if (self.Team != null && target.Team != null &&
        self.Team.m_TeamType == target.Team.m_TeamType)
    {
        return true;
    }
    return false;
}
```
在 `WemobaPatcher.cs` 对 `Moba.BattleInputHander::HandlePick` 在调用 `BattleActorPicker::SetTarget`（`IL_0077`）前插入 `ShouldRejectPickTarget(controlled, target)` 检查，命中即 `ret`，彻底封死延迟 `cmd_id = 7` 把已死亡敌方英雄或同阵营队友写回 `curAim` 的路径。
