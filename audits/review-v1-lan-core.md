# WeMOBA LAN 核心代码双轮交叉审计报告（v1.0-lan-stable）

> **审计范围**：只读审计，未修改任何 `.cs`、`.ts`、`build.sh` 或 `.apk` 文件。
> **已覆盖文件**：`WemobaLanLockstepDriver.cs`（1242 行）、`WemobaLanSession.cs`（1727 行）、`WemobaLanSocket.cs`（619 行）、`LanProtocol.cs`（593 行）、`WemobaLanDetRandom.cs`（813 行）、`WemobaLanRoomOverlay.cs`（91 行），并交叉核验 `LanHooks.cs`（聊天/结算/商店相关钩子）及服务端 `room_manager.ts`（3090 行）、`protocol.ts`（861 行）。

---

## 一、核心结论概览

本轮双轮逐行交叉审计未发现会导致日常正常对局直接崩溃或大面积不同步的 P0 阻断问题；但定位出 **4 项 P1（高优）** 与 **4 项 P2（建议）** 隐藏风险，涉及结算看门狗竞态、断线期间投降丢包、超长断线重放历史裁剪死循环、商店快速连点无防抖等场景。同时已排除多项疑似误报（详见“已复核通过 / 排除误报”）。

---

## 二、问题清单（按严重度分级）

### P1（高优）

#### [P1-1] `7.5s` 看门狗早于原生 `showResultTime = 8s` 且 `ResultFrame` 传参为 `null`
- **位置**：`wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:809-818, 900-905`
- **触发路径**：
  1. 对局结束且剩余缓存帧排空后，`_postMatchTotalElapsed` 从 `0` 开始按真实墙钟计时（第 742–756 行）。
  2. 当遇到投降/无特效路径（原生 `showResultTime = 8s`）或帧率波动/卡顿时，`7.5s` 阈值先于原生流程触发 `ForceShowSettlementOrFallbackExit()`。
  3. 该方法第 902 行直接调用 `UIManager.Instance.EnableInterface("ResultFrame", null, null, false)`（参数为 `null` 而非 `res`），随后第 904–905 行立即执行 `DoWillFinishBattle(); CheckAndFinishBattleIfNeeded();` 触发 `CleanBattle()`。
  4. 此外，第 814 行的 `12.0s` 看门狗 `ForceExitBattleToLobby()` 未检测 `ResultFrame` 是否已显示；若某种异常路径导致 `m_bBattleIsFinished` 仍为 `false` 但结算界面已打开，12s 到期将强制 `ChangeScene("mainmenu")` 踢回大厅。
- **证据代码**：
  ```csharp
  if (_postMatchTotalElapsed >= 7.5f && !_forcedResultFrame && !m_bWillEndBattle && !m_bBattleIsFinished)
  {
      ForceShowSettlementOrFallbackExit();
      return;
  }
  if (_postMatchTotalElapsed >= 12.0f && !_forcedLobbyExit)
  {
      ForceExitBattleToLobby();
      return;
  }
  ```
  ```csharp
  if (UIManager.Instance != null)
  {
      UIManager.Instance.EnableInterface("ResultFrame", null, null, false);
  }
  DoWillFinishBattle();
  CheckAndFinishBattleIfNeeded();
  ```
- **最小手术修复**：
  1. 将 `7.5f` 上调至 `9.5f`（留出高于原生 `showResultTime = 8s` 的安全余量），避免抢跑正常结算动画。
  2. `ForceExitBattleToLobby()` 前先判断 `ResultFrame` 是否已激活；若已打开则不再强制切场景。
  3. `EnableInterface("ResultFrame", ...)` 确认传入 `res`（或校验 `ResultFrameCtrl` 对 `null` 参数的兼容性）。

#### [P1-2] 断线瞬间本地发起投降时 `END_MATCH_REQ` 静默丢失，导致双端状态永久撕裂
- **位置**：`wemoba-lan/client-patch/runtime/WemobaLanSession.cs:893-927`
- **触发路径**：
  1. 发起投降方在网络闪断瞬间触发 `ReportEndMatch(winningTeam, "SURRENDER")`。
  2. 第 903 行无条件将 `MatchEndReported = true` 且第 907 行清空 `_nextAutoReconnectTime = 0f`。
  3. 第 910 行检查 `if (Socket.IsConnected)` 为 `false`，`END_MATCH_REQ` 被直接跳过，且不再自动重连补发；结果本端退出对局，对端手机永远停留在战斗中等待服务器继续推帧。
- **证据代码**：
  ```csharp
  MatchEndReported = true;
  LastMatchWinningTeam = resolvedWinTeam;
  LastMatchEndReason = resolvedReason;
  _nextAutoReconnectTime = 0f;
  ...
  if (Socket.IsConnected)
  {
      ...
      Socket.SendJson(MsgType.END_MATCH_REQ, req);
  ```
- **最小手术修复**：
  - 增加 `_pendingEndMatchReq`（保存 `match_id`、`winning_team`、`reason`）。当 `ReportEndMatch` 调用时若 `!Socket.IsConnected`，保留重连并在 `RECONNECT_RESP` 成功后优先补发 `END_MATCH_REQ`。

#### [P1-3] 长时断线触发服务端 `frameHistory` 裁剪（`historyClipped`）后客户端陷入无限 `REPLAY_REQ` 死循环
- **位置**：
  - 客户端：`wemoba-lan/client-patch/runtime/WemobaLanSession.cs:1071-1086, 1345-1361`
  - 客户端：`wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:834-843`
  - 服务端：`wemoba-lan/server/src/room_manager.ts:2173-2209`
- **触发路径**：
  1. 玩家切后台/断网超过服务端 `MAX_FRAME_HISTORY_BYTES`（6 MiB）保留窗口后重连。
  2. 服务端 `handleReplayReq` 在第 2173 行判定 `historyClipped = fromFrame > 0 && fromFrame < earliest`，从 `earliestBufferedFrame`（大于客户端请求的 `nextFrameNo`）开始回包。
  3. 客户端 `REPLAY_RESP` 仅将收到的帧写入 `_frameBuffer`，从未检查回包最小帧号是否大于 `LastExecutedFrame + 1`；`StepLockstepFrames()` 继续按 `nextFrameNo = _currFrame + 1` 查找并每 0.8s 重发 `SendReplayReq(nextFrameNo, 0)`，玩家永久卡死在旧帧。
- **证据代码**：
  ```csharp
  // WemobaLanLockstepDriver.cs:836-842
  if (!WemobaLanSession.TryConsumeServerFrame(nextFrameNo, out fb))
  {
      if (WemobaLanSession.HighestReceivedFrame > nextFrameNo)
      {
          WemobaLanSession.SendReplayReq(nextFrameNo, 0);
      }
      break;
  }
  ```
- **最小手术修复**：
  - 当服务端 `REPLAY_RESP` 返回 `fromFrame > LastExecutedFrame + 1`（发生历史裁剪）时，客户端明确提示“离线过久，无法继续同步当前帧”，停止无意义重发并引导用户退出重进或返回大厅（帧同步无法凭空跳过已裁剪的逻辑帧）。

#### [P1-4] 联机商店 `BUY_ARM` / `BUY_ATTR_ARM` 快速连点无防抖，可连续排队多次消费
- **位置**：`wemoba-lan/client-patch/runtime/LanHooks.cs:1759-1828, 1849-1886`
- **触发路径**：
  1. `InterceptShopSell`（第 1845 行）在入队后立即调用 `ClearShopSelectionAndDetail(shop)`，可避免连点重复出售 UI 异常。
  2. `InterceptQuickBuyArm`、`InterceptShopBuy`、`InterceptShopBuyAttr` 均未做短时防抖或待确认金币预扣。若玩家金币足够购买 2 次属性药/合成件，在一个 RTT（约 66–200ms）内快速双击会入队 2 条有效 `ExtCmdId` 指令，在权威帧执行时连续扣费两次；若金币只够 1 次，则第 2 条会在帧执行端被静默丢弃且无反馈。
  3. **注**：因权威扣费在 `ExecuteExtendedFrameCommand`（`WemobaLanLockstepDriver.cs:1058-1112`）中按帧统一执行，**不会产生双端金币不同步或负数超买**。
- **最小手术修复**：
  - 为 `BUY_ARM` / `BUY_ATTR_ARM` 添加 0.25s 级别的同 `armId` 入队防抖（或在客户端记录未决购买金额预检）。

---

### P2（建议）

#### [P2-1] `LanHooks.OnBattleComplete` 的 `ResultType` 蓝红映射写反（当前被上游覆盖，属潜伏缺陷）
- **位置**：`wemoba-lan/client-patch/runtime/LanHooks.cs:1543-1551`
- **证据代码**：
  ```csharp
  int rt = (int)res.ResultType;
  if (rt == 1)
  {
      winTeam = WemobaLanSession.MyTeam;
  }
  else if (rt == 2)
  {
      winTeam = (WemobaLanSession.MyTeam == 1) ? 2 : 1;
  }
  ```
- **说明**：`Moba.BattleResultType` 为绝对阵营枚举（`RedWin = 1 -> winning_team = 2`，`BlueWin = 2 -> winning_team = 1`）。当前 `WemobaLanSession.ResolveAuthoritativeBattleOutcome()`（第 802–889 行）会优先读取 `res.ResultType` 覆盖掉错误的 fallback 值，因此正常路径未翻转；但若未来调整调用链，该潜伏错误会被暴露。建议同步修正为 `rt == 1 -> 2, rt == 2 -> 1`。

#### [P2-2] `ReportEndMatch` 与 `MATCH_ENDED` 立即发送 `LEAVE_ROOM_REQ`，不利于战后留在原房间“再来一局”
- **位置**：`wemoba-lan/client-patch/runtime/WemobaLanSession.cs:918-922, 1327-1332`
- **说明**：服务端 `handleEndMatch` 已正确先广播 `MATCH_ENDED` 并重置房间至 `LOBBY`，再处理后续 `LEAVE_ROOM_REQ`（TCP 保序无竞态）。但客户端在战后立刻退房，导致所有玩家看结算面板时房间已被解散，需重新建房拉人。若后续规划“结算后一键返回原房间”，可延迟到玩家真正离开大厅或点击“返回房间”时再发 `LEAVE_ROOM_REQ`。

#### [P2-3] 局内聊天 `senderRoleId` 未检查与本地 `myPlayerId` 的极端碰撞
- **位置**：`wemoba-lan/client-patch/runtime/LanHooks.cs:656`（对比大厅聊天第 760–764 行）
- **说明**：大厅聊天已对 `senderUid == myUid` 做 `+ 100UL` 避让，但局内聊天直接取 `910001UL + slot`。虽然正式账号 ID 基本不会落在 `910001..910010`，建议保持两端一致性处理。

#### [P2-4] `OnResumeFromBackground()` 的 3.5s 探测超时在弱网唤醒下偏激进
- **位置**：`wemoba-lan/client-patch/runtime/WemobaLanSocket.cs:29, 73-100`
- **说明**：切后台 10–60s 后回到前台，弱网 4G/5G NAT 唤醒偶发超过 `3500ms`，会主动断开其实仍存活的 TCP 并走 1.5s 后自动重连。虽有自动重连兜底不会卡死，但适当放宽至 `5000ms` 可减少无谓断线重连体感。

---

## 三、已复核通过 / 排除误报

1. **正常水晶爆裂结算不会被 `12.0s` 看门狗踢出（已排除误报）**：
   - `OnUpdate()` / `OnFixedUpdate()` 仅在 `m_bBattleRuning && !m_bBattleIsFinished` 时调用 `StepLockstepFrames()`。正常 6–8s 结算后 `CheckAndFinishBattleIfNeeded()`（`WemobaLanLockstepDriver.cs:855-867`）将 `m_bBattleIsFinished` 置为 `true`，`12.0s` 看门狗不会触发。
2. **远程投降胜负方向（已复核通过）**：
   - `WemobaLanLockstepDriver.cs:666` 中 `surrenderingTeamId = (winningTeam == 2) ? 1 : 2`，蓝投降（`winningTeam=2`）传 `teamID=1` 得 `RedWin`，红投降（`winningTeam=1`）传 `teamID=2` 得 `BlueWin`，双端无翻转。
3. **局内聊天自发消息去重与阵营隔离（已复核通过）**：
   - 客户端发 `ROOM_CHAT_REQ` 后不本地先插，等服务端 `ROOM_CHAT_BROADCAST` 回显；`battle_team` 在服务端 `broadcastJsonToTeam` 与客户端 `chat.Team != MyTeam` 双重过滤。
   - **重连不恢复聊天记录**：服务端 `room_manager.ts` 设计上不落盘聊天明文（隐私保护），重连后无历史消息重放属预期行为。
4. **确定性随机与第二局静态状态重置（已复核通过）**：
   - `WemobaLanDetRandom.SeedAll()`（第 72–86 行）先初始化 `BattleRandMgr.Inst` 再清零 `_detRandomCounter` / `_visualRandomCounter`，已消除冷启动与热重启第二局 RNG 偏移。
   - `_visualOnlyScopeDepth` 隔离渲染帧 RNG 与 15Hz 权威逻辑 RNG。
   - `ResetOnlineState()` 与 `WemobaLanLockstepDriver.OnDeInit()` 完整清理帧缓冲、映射表、`OnlineChatMaskedRoleIds`、`matchNameDict`、`EChatChn.Team` 与 `Time.timeScale`。
