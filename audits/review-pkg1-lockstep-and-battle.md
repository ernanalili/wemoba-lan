# 包 1 联机核心只读代码复查报告（`12aab49..11b6519`）

> **审计范围**：仅基于 `git diff 12aab49..11b6519` 对以下 3 个文件做逐行只读复查，未修改任何源码、构建脚本或 APK，未做全量反汇编：
> - `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs`
> - `wemoba-lan/client-patch/runtime/LanHooks.cs`（`11b6519` 改动部分）
> - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs`

---

## 一、总体结论

- **P0（阻断）**：**0 项**
- **P1（高优）**：**2 项**（`InterceptOnlineBattleTimerUpdate` 在 `_startCountDown > 0` 时 `else` 分支提前触发 `GO()`；`ForceShowSettlementOrFallbackExit` 置位 `_forcedResultFrame` / `m_bBattleRuning=false` 后导致 `14.0s` 兜底退大厅看门狗成为死代码）
- **P2（建议）**：**2 项**（全局未限 `IsOnlineGame` 的 `ShouldRejectSetTarget` 建议确认无友方点选技能依赖；`GetNatureGrowthDescNoGeneric` 反射失败时静默退回 `baseGold=2, goldIncr=0` 可能影响 1913 无限火力等特殊模式）

---

## 二、真 Bug 清单（按 P0/P1/P2 分级）

### P1（高优）

#### [P1-1] `InterceptOnlineBattleTimerUpdate` 在 `timer._elapsedSec < 0` 时误入 `else` 分支提前触发 `GO()`
- **位置**：`wemoba-lan/client-patch/runtime/LanHooks.cs`（`InterceptOnlineBattleTimerUpdate` 中 `if (timer._elapsedSec >= 0 && timer._elapsedSec <= (int)timer._countDown) ... else ...`）
- **触发路径**：
  - 当任意模式配置了 `timer._startCountDown > 0` 时，对局第 0 秒（`tsec = 0`）计算出的 `timer._elapsedSec = tsec - (int)timer._startCountDown` 为负数。
  - 由于 `if` 条件要求 `timer._elapsedSec >= 0`，负数会直接落入 `else` 分支，**在第 0 帧立即调用 `timer.GO()` 与 `UpdateBattleStartCountdown(0)`**，跳过开局倒计时显示。
- **最小修法**：
  - 将 `else` 改为 `else if (timer._elapsedSec > (int)timer._countDown)`，负数阶段保持等待而不触发 `GO()` 与倒计时清零。

#### [P1-2] `ForceShowSettlementOrFallbackExit()` 执行后 `14.0s` 兜底退大厅看门狗变为死代码
- **位置**：`wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:396-405, 427-436, 773-778, 976-1011`
- **触发路径**：
  1. `9.5s` 时触发 `ForceShowSettlementOrFallbackExit()`，调用 `UIManager.Instance.EnableInterface("ResultFrame", null, res, false)` 后立即设置 `_forcedResultFrame = true` 与 `m_bBattleRuning = false`（刻意不销毁 `CurrentBattle` 以便 `ResultFrame` 读取统计）。
  2. 随后 `OnUpdate()` 与 `OnFixedUpdate()` 因 `!_forcedResultFrame` 为 `false` 不再调用 `StepLockstepFrames()`。
  3. 若 `ResultFrame` 异步加载失败或异常未能激活，第 `915` 行的 `14.0s` `ForceExitBattleToLobby()` 兜底永远不会执行，玩家仍会被卡住。
- **最小修法**：
  - 仅在 `IsResultFrameOpenOrLoading()` 返回 `true` 后才彻底停跑；或在 `OnUpdate()` 中保留一个不依赖 `m_bBattleRuning` 的轻量 wall-clock 检查：当 `_forcedResultFrame && !IsResultFrameOpenOrLoading() && _postMatchTotalElapsed >= 14.0f` 时调用 `ForceExitBattleToLobby()`。

---

### P2（建议）

#### [P2-1] `ShouldRejectSetTarget` / `ShouldRejectPickTarget` / `OnPostResetTargetList` 未限 `IsOnlineGame`，需确认无“点选友方”技能
- **位置**：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs`（`ApplyOnlineLockstepDesyncAndTargetFixes` 第 4 段）、`wemoba-lan/client-patch/runtime/LanHooks.cs`（`ShouldRejectSetTarget`）
- **说明**：
  - 这组切敌/切塔钩子对**联机与离线全局生效**，拒绝所有同阵营目标（`controlActor.Team.m_TeamType == target.Team.m_TeamType`）。
  - 在 WeMOBA 中，友方辅助/套盾/治疗目标通常走独立的 `mExtFriendActor` 字段而非 `curAim`/`SetTarget`，且全局生效同时修复了离线切塔与误锁死人问题；但仍建议在后续全英雄技能排查时确认没有任何英雄技能通过 `BattleActorPicker.SetTarget` 锁定友方目标。

#### [P2-2] `GetNatureGrowthDescNoGeneric` 失败时静默退回 `baseGold = 2, goldIncr = 0`
- **位置**：`wemoba-lan/client-patch/runtime/LanHooks.cs`（`GetNatureGrowthDescNoGeneric` / `InterceptOnlineBattleTimerUpdate`）
- **说明**：
  - 若 `GameDataMgr.GetGameData<PVPNatureGrowthDesc>(int)` 反射查找失败或某个特殊模式（如 1913 无限火力）查表返回 `null`，将静默使用 `baseGold = 2, goldIncr = 0` 且无警告日志，可能造成自然涨钱倍率低于预期。
  - **最小修法**：缓存失败前打印一次 `Debug.LogWarning("[WemobaLan] PVPNatureGrowthDesc missing for mainland=" + mainlandId)` 便于真机排查。

---

## 三、六大高危雷区逐项核验结论

1. **断线 AI 托管与重连交接（已核验通过）**：
   - 服务端广播 `SET_AUTO_AI(t1=1)` 后，客户端在 `ExecuteExtendedFrameCommand` 将 `rs.AutoAiEnabled = true`，`WemobaLanSession.ShouldActorUseAutoAI(actor)` 立即返回 `true`。
   - `IsHumanControlledOperationActor`（返回 `false`）、`ShouldBlockOnlineHumanAutoFlag`（返回 `false`）、`ShouldSkipOnlineHeroAIFoundation`（返回 `false`）及 `EnforceHumanHeroesNoAutoAI`（跳过托管角色）均**正确放行 AI 接管**，不会锁死原地站桩。
   - 玩家重连收到 `SET_AUTO_AI(t1=0)` 后，`rs.AutoAiEnabled = false`、`EnableAutoAI(false)`、`SetAIAutoHostMode(0)`、`SyncSingleActorArmAI(..., false)` 干净恢复真人控制，且每帧结束后 `EnforceHumanHeroesNoAutoAI()` 防止残留 AI 标志复活。
2. **`InterceptOnlineBattleTimerUpdate` 确定性逻辑时钟（发现 P1-1 / P2-2）**：
   - 离线模式 `!WemobaLanSession.IsOnlineGame` 直接 `return false` 100% 走原版 `BattleTimer::Update`。
   - `tsec = frames / fps` 为整数 15Hz 逻辑帧计算，无 `Time.time` 墙钟分叉；`OpenDoor()`、`PlayStartVoice()`、`UpdatePlayerGold`、`UpdateKillingSoundQueue` 均在权威帧节奏下推进。
   - 仅需修复 `timer._elapsedSec < 0` 落入 `else` 分支提前 `GO()` 的边界（**P1-1**）及补一条查表失败告警（**P2-2**）。
3. **切敌/切塔过滤（已核验，附 P2-1 提醒）**：
   - `InterceptOnlineCreateLockInput` 严格限 `IsOnlineGame`，基于 `MySlot + 1` 取 `myActor`，5v5/3v3/1v1 均通用；`lt == 1` 只锁存活可敌方英雄，`lt == 2` 同时收集防御塔/水晶与小兵/野怪并按攻击范围优先级排序。
   - `ConvertActorTypeToTargetSelectType` 将 `3=Boss/龙`、`4/5/6=塔/水晶` 归入 `TST_DOG_FACE`，避免污染英雄切敌环。
   - 仅提示在后续全英雄排查中关注是否有技能通过 `SetTarget` 选友方（**P2-1**）。
4. **空白结算页修复与二次开局清理（发现 P1-2，清理已通过）**：
   - `PrepareAuthoritativeBattleResultAndStats` 确保 `BattleResult` 非空、`ResultType` 正确（`BlueWin=2`, `RedWin=1`），并在 `pvcBattleStatistic == null` 时补齐 `mBlueTeamHeros` / `mRedTeamHeros`（筛选 `ActorType == 0`）后调用 `CalcKDA()` / `SetMVP()` / `SetPVCBattleStatistic()`。
   - `OnBattleComplete` 中 `ResultType` 映射已修正为绝对阵营（`1 -> 2, 2 -> 1`）。
   - 二次开局清理：`ExecutedAuthoritativeFrames`、`_forcedResultFrame`、`_forcedLobbyExit`、`LanHooks.ResetOnlineBattleHooksState()`（含商店防抖计时器与锁定目标缓存）、`OwnerPlayerObjID = 0` 均已完整重置。
   - 仅需修复 `9.5s` 执行后 `14.0s` 兜底退大厅看门狗失活的问题（**P1-2**）。
5. **`WemobaPatcher.cs` IL 织入安全性复核（全部安全，0 P0）**：
   - `ReplaceIsPlayerCallsInMethod`、`ReplaceIsSwitchByDistFieldReadsInType`、`GuardAimNoTargetTipsInOperationMethod`、`InsertBeforeEveryRet`、`AISystem::SetSeekNormalFlags`（含 `AssertNoExternalBranchTargetsRange`）、`AISystem::CmdMoveForward`（含 `AssertNoExternalBranchTargetsRange`）、`ReplaceNullCanBeSelectWithArg0`、`BattleInputHander::HandlePick`（`Brtrue retIns`）、`PrependArg1Sanitizer` 全部满足栈平衡且短跳转已先执行 `ExpandShortBranches`。
6. **离线单机回归检查（已核验通过）**：
   - `ResolveLocalBattleTeamType` 重置 `OwnerPlayerObjID = 0` 修复了红方联机切回离线蓝方时染绿敌人的跨局残留。
   - 时钟、锁敌按键、AI 封禁、操作归一化、`isSwitchByDist`、`AloneScanerEffect` 均正确由 `IsOnlineGame` 隔离，离线单机保持原版行为。
