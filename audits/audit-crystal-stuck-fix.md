# 水晶爆裂后卡死在 `14:11` 与 `EasyJoyStickHandle::OnJoystickMoveEnd` 空指针根因审计与修复方案

## 1. 现象与现场证据

- **截图证据**（`wemoba-lan/audits/ref-crystal-explode-stuck.png`）：蓝方水晶位置已是空灰蓝色坑位（水晶模型已被销毁），但战斗 HUD（`GamePlay5V5`、`MiniMap`、`CombatInterface`、摇杆、技能/普攻按钮、顶部比分 `20 vs 10`、计时 `14:11`、FPS `60`）**全部仍然可见**，小地图上已无英雄图标。
- **服务端日志时间线**：
  - `10:25:14`：3 人对局开局（蓝方 `slot=0` 真机 vs 红方 `slot=6` 真机 + `slot=5` 测试，5v5 无限火力 `mapId=1913`）。
  - `10:39:19.729`（`durationSec=845.6` ≈ `14:05`，`finalFrame=12812`）：红方 `slot=6` 上报 `match_ended winningTeam=2 reason=BASE_DESTROYED`。
  - `10:39:19.749`：蓝方真机收到 `MATCH_ENDED`，将 `MatchEndReported = true` 并发送 `LEAVE_ROOM_REQ`。
  - 蓝方真机在 `14:11`（爆炸后 6 秒）永久卡死，持续约 13 分钟（至 `10:53`）；触碰摇杆报错：
    `NullReferenceException: Object reference not set to an instance of an object at Moba.EasyJoyStickHandle.OnJoystickMoveEnd (.MovingJoystick move)`。

## 2. IL 与源码双重根因定位

### 2.1 P0 主根因：`WemobaLanLockstepDriver.cs` 死锁破局器被永久清零 + 结算兜底缺失

反汇编 `game-adventure-v55-merged-a16.apk` 内 `Assembly-CSharp.dll` 后确认完整结算状态机链条：

1. **`Moba.BattlePvcMobaResultEvaluator::OnBaseDestroyed`**
   - 蓝方水晶（`m_TeamType == 1`）被毁 -> 设置 `ResultType = 1 (RedWin)`、`BattleWinType = 3 (KILL_BASE)`、`m_bBattleEnd = true`。
   - `MobaGameType.gameType == 0` 时调用 `PlayBattleEndMovie()`（镜头移向蓝方水晶并执行 `behavior.Destruct()`，产生**空水晶坑**）和 `OnBattleFinished()`（`BattleServerLogicCtrl.Default == false` 时跳过官方服结算请求）。
2. **`Moba.PVCMobaBattle::OnFixedUpdate`**
   - `IL_0078`：当 `CheckRunningComplete() && mBattleStateMachine.GetCurRunStateID() != 2` 时，调用 `mBattleStateMachine.ChangeState(2)` 进入 `Moba.PvcMobaPhase_Complete`。
3. **`Moba.PvcMobaPhase_Complete::OnEnter(Battle)`**
   - 设置 `m_StartTime = Time.fixedTime`、`showEfxTime = 6`、`showResultTime = 8`，并立即调用 `battle.OnCleanBattleUI(true)`（隐藏 `GamePlay5V5`、`MiniMap`、`CombatInterface` 等战斗 UI）。
   - **关键推论**：截图中战斗 UI 全部仍在，说明蓝方客户端在 `14:05 -> 14:11` 期间 `PvcMobaPhase_Complete::OnEnter()` / `OnCleanBattleUI(true)` 未能完整执行，或 `OnFrame()` 未能触发 `ResultFrame`。
4. **`Moba.PvcMobaPhase_Complete::OnFrame(Battle, int)`**
   - 使用 **`UnityEngine.Time.fixedTime - m_StartTime >= 6f`**（或 `>= 8f`）判定是否调用 `CleanBattle()`（进而调用 `BattleDriver.Instance.DoWillFinishBattle()` 将 `m_bWillEndBattle = true`）并弹出 `BattleResultEfxWin`/`Lose` 或 `ResultFrame`。
   - 相比之下，`WemobaLanLockstepDriver.StepLockstepFrames()` 使用 `Time.realtimeSinceStartup` 驱动后置空帧；一旦 `Time.fixedTime` 滞后、异常中断或 `OnEnter`/`OnFrame` 抛出异常，客户端会无限停留在空水晶坑画面。
5. **`WemobaLanLockstepDriver.cs` 致命 Bug（原文件第 726–731 行）**：
   ```csharp
   if (CurrentBattle != null && CurrentBattle.CheckRunningComplete())
   {
       _postMatchUnfinishedElapsed = 0f;
   }
   ```
   一旦水晶爆炸使 `CheckRunningComplete()` 返回 `true`，`_postMatchUnfinishedElapsed` 在每一帧都被**永久重置为 `0f`**，导致 `if (_postMatchUnfinishedElapsed >= 5.0f)` 死锁破局器**永远无法触发**！

### 2.2 P0 次根因：`TerminateBattle(false, true, true)` 留下僵尸引用 + `EasyJoyStickHandle::OnJoystickMoveEnd` 缺少空指针守卫

1. **`MAMI.TransAction::CleanBattle()`** 调用 **`Moba.BattleDriver::TerminateBattle(false, true, true)`**（注意首个参数 `isClean == false`）：
   - `IL_0000..003f`：清空并将 `mLastInputCollection = null`、`mCurrentInputCollection = null`。
   - `IL_006f..0080`：执行 `CurrentBattle.OnDeInit()`（清理小地图英雄图标与战斗数据）。
   - `IL_008c..00a0`：因 `isClean == false`，**跳过**清空 `CurrentBattle`、`BattleUitls.CurrentBattle`、`BattleDriver.instance`！导致战场处于半销毁“僵尸态”。
2. **`Moba.EasyJoyStickHandle::OnJoystickMoveEnd(MovingJoystick)`**（原 IL）：
   - `IL_0000..0014`：仅检查 `BattleDriver.Instance != null && BattleUitls.CurrentBattle != null`。
   - `IL_0015..0063`：**未判空**直接解引用 `CurrentBattle`、`PlayerManager`、`V.M` 以及已被 `TerminateBattle` 置空的 `CurrentInputCollection`，玩家抬手触碰摇杆必抛 `NullReferenceException`。

## 3. 根治修复方案（最小改动、零破坏）

### 3.1 `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs`

引入**绝不被 `CheckRunningComplete()` 重置**的绝对挂钟看门狗 `_postMatchTotalElapsed`：
- **字段与初始化**：在 `WemobaLanLockstepDriver` 新增 `_lastPostMatchWallTime`、`_postMatchTotalElapsed`、`_forcedResultFrame`、`_forcedLobbyExit`，并在 `OnInit()` / `OnDeInit()` 重置。
- **分级兜底机制**（在 `StepLockstepFrames()` 的 `if (WemobaLanSession.MatchEndReported)` 分支）：
  1. `wallDt = now - _lastPostMatchWallTime`（钳位至 `[0, 0.5]`），持续累加 `_postMatchTotalElapsed`。
  2. **1.5s**（`!CheckRunningComplete()`）：调用 `ApplyRemoteAuthoritativeSettlement(wt, false)` 补发远端权威结算。
  3. **7.5s**（`_postMatchTotalElapsed >= 7.5f` 且 `!m_bWillEndBattle && !m_bBattleIsFinished`）：触发 `ForceShowSettlementOrFallbackExit()`，清理 `ResultData` 缓存列表、补全 `BattleResult`、调用 `battle.OnCleanBattleUI(true)`、弹出原生 `ResultFrame`，并置位结束标志。
  4. **12.0s**（`_postMatchTotalElapsed >= 12.0f`）：硬死锁破局器触发 `ForceExitBattleToLobby()`，展示提示后调用 `DoWillFinishBattle()` / `CheckAndFinishBattleIfNeeded()`，并沿用 `ResultFrameCtrl::ClickContinue` 的原生 IL 路径切回大厅：
     ```csharp
     CoreEntry.transActionMgr.ChangeScene(
         (SceneType)1,
         "mainmenu",
         false,
         true,
         (SceneUtilsType)11,
         null,
         BattleServerLogicCtrl.pvpModeTypeForJumpEntry);
     ```
- 原先 `_postMatchUnfinishedElapsed >= 5.0f` 分支同步复用 `ForceShowSettlementOrFallbackExit()`。

### 3.2 `wemoba-lan/client-patch/runtime/LanHooks.cs`

新增非泛型静态入口 `ShouldIgnoreJoystickMoveEnd(EasyJoyStickHandle handle)`：

```csharp
public static bool ShouldIgnoreJoystickMoveEnd(EasyJoyStickHandle handle)
{
    BattleDriver drv = BattleDriver.Instance;
    Battle battle = (drv != null) ? drv.CurrentBattle : null;
    bool invalid = (drv == null ||
                    battle == null ||
                    battle.PlayerManager == null ||
                    drv.CurrentInputCollection == null ||
                    V.M == null ||
                    drv.m_bBattleIsFinished ||
                    drv.m_bWillEndBattle ||
                    WemobaLanSession.MatchEndReported ||
                    battle.CheckRunningComplete());
    if (invalid)
    {
        if (handle != null)
        {
            handle.isMoving = false;
        }
        try
        {
            BattleActorPicker.IsJoystickInUse = false;
        }
        catch
        {
        }
        return true;
    }
    return false;
}
```

### 3.3 `wemoba-lan/client-patch/patcher/WemobaPatcher.cs`

在 `ApplyTeammateAvatarCameraSwitchHooks` 中追加一行注入：

```csharp
PrependBoolInterceptVoid(
    RequireMethod(joyType, "OnJoystickMoveEnd", 1),
    ImportHook(mod, hooksType, "ShouldIgnoreJoystickMoveEnd", 1),
    Instruction.Create(OpCodes.Ldarg_0)
);
```

## 4. 隔离原型编译与静态门禁验证结果（`/tmp/gemini_crystal_stuck`，已清理）

> **边界合规说明**：未修改工作区任何 `.cs` / `.ts` / `build.sh` / `.apk` 文件。全部编译、注入与门禁校验均在临时副本 `/tmp/gemini_crystal_stuck` 中完成（副本中发现并仅在临时文件里屏蔽了并行任务当时正编辑中的 2 处无关编译报错：`WemobaLanNativeRoomUI.ApplyTeamPanelLayoutAndTypography` 缺失与 `LanHooks.cs:1414` 的 `GetComponentsInChildren` 泛型推断，不涉及本方案代码）。

- **`WemobaPatcher.exe` 编译**（`-target:exe -optimize+ -warnaserror`）：**通过（0 error / 0 warning）**
- **`--prepare`**：**通过**
- **`WemobaLanRuntime.dll` 编译**（`mcs -nostdlib -sdk:2 -target:library -optimize+ -warnaserror`）：**通过（0 error / 0 warning）**
- **`--apply`**（使用 `wemoba-lan/hd-map/etc2_hd/HDScenes_etc2_2x.unity3d`）：**通过**
- **`--verify-notserialized`**：**通过**（`Verified IsNotSerialized safety on all 747 promoted non-SerializeField instance fields`）
- **Mono.Cecil 静态门禁检查**：
  - `OnGUI count`: **0**
  - `Generic MethodSpec (patched -> WemobaLanRuntime)`: **0**
  - `Generic MethodSpec (WemobaLanRuntime -> Assembly-CSharp)`: **0**
  - 注入后 `Moba.EasyJoyStickHandle::OnJoystickMoveEnd` 头部 IL 已确认为：
    ```
    IL_0000: ldarg.0
    IL_0001: call System.Boolean WemobaLan.LanHooks::ShouldIgnoreJoystickMoveEnd(Moba.EasyJoyStickHandle)
    IL_0006: brfalse IL_000c
    IL_000b: ret
    ```
- **备注**：macOS Homebrew Mono 6.14.1 的 `monodis` 对新编译 `WemobaLanRuntime.dll` 出现工具本身 segfault (exit 139)，已改用 Mono.Cecil 编写独立门禁检查器与 IL 反汇编器完成 100% 校验。
