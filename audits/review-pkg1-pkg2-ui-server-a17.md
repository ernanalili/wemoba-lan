# 包 1（选人/会话/服务端）+ 包 2（全面屏与 Android 17）只读代码深度复查报告

- **审查范围**：`git diff 12aab49..5b60950`（含提交 `11b6519` 包 1 与 `5b60950` 包 2）
- **实证基线**：
  - 服务端：`wemoba-lan/server/src/{config.ts, protocol.ts, room_manager.ts}`
  - 客户端补丁与打包链：`wemoba-lan/client-patch/{build.sh, patcher/patch_manifest.py, patcher/repack_apk.py, patcher/sign_apk.py, runtime/WemobaLanSession.cs, runtime/WemobaLanNativeRoomUI.cs, runtime/WemobaLanLockstepDriver.cs, runtime/WemobaLanDetRandom.cs, runtime/LanHooks.cs}`
  - 二进制反汇编与成品包实测：`game-adventure-v55-merged-a16.apk`（`UnityEngine.dll`、`Assembly-CSharp.dll`）与 `wemoba-lan/client-patch/out/wemoba-lan-pkg2-a17-fullscreen-signed.apk`
- **审计性质**：100% 严格只读（未修改任何源码、脚本或 APK，未执行 `build.sh` 或创建测试文件）

---

## 一、总体结论与分级汇总

经对 `12aab49..5b60950` 全部改动逐行走读，并结合 `monodis` 反汇编 `UnityEngine.dll` / `Assembly-CSharp.dll` 与实包 ZIP 偏移核验：
- **`P0`（安装包解析失败 / 启动反射崩溃 / 必现空指针闪退）**：**0 项**。
  - `patch_manifest.py` 二进制 AXML 字符串重映射、ResourceID 属性升序重排与 4 个 `android:exported` 补齐全部通过实包校验；
  - `out/wemoba-lan-pkg2-a17-fullscreen-signed.apk` 签名后 `resources.arsc` 保持 `ZIP_STORED` 且 `data_offset = 582156344`（`mod 4 == 0`）严格 4 字节对齐；
  - `UnityEngine.dll` 中 `AndroidJavaObject` 仅有唯一公开泛型 `GetStatic<FieldType>(string)`，`LanHooks.ApplyAndroidFullscreenAndCutout` 反射调用**不会抛出 `AmbiguousMatchException`**，也无跨模块泛型 `MethodSpec`。
- **`P1`（高危实战真 Bug：特定时序/跨模式/弱网下必现逻辑穿透、追帧误熔断、待补发投降丢失或 UI 状态污染）**：**共 6 项**。
- **`P2`（防御性边界加固）**：**共 3 项**。

| 编号 | 级别 | 所属雷区 | 精确位置（`文件:行号`） | 核心问题一句话定性 |
| :--- | :---: | :--- | :--- | :--- |
| **BUG-P1-01** | **P1** | 雷区 1：同队防撞英雄 | `room_manager.ts:1158, 1342-1359, 1592-1607`<br>`WemobaLanDetRandom.cs:544-563` | `handleJoinRoom` / `handleSwitchTeam` / `handleStartMatch` 均未做同队重英雄校验，红方换边到蓝方（或带默认英雄加房）可直接绕过防重，反向踢掉原队友英雄甚至将同队双同英雄带入正式对局 |
| **BUG-P1-02** | **P1** | 雷区 1：同队防撞英雄 | `room_manager.ts:1388-1409`<br>`WemobaLanSession.cs:717-737, 1264-1268`<br>`WemobaLanNativeRoomUI.cs:2635-2687` | 2 名队友毫秒级同点同一英雄时，被服务端 `HERO_ALREADY_PICKED` 拒绝一方仅弹 Toast，中央 3D 舞台模型与 `SelectedHeroId` 停留在被拒英雄上不回滚，且同包捎带的 `summoner_skill_2=1` 阶段信号被一并丢弃 |
| **BUG-P1-03** | **P1** | 雷区 2：追帧 `REPLAY_RESP` | `WemobaLanSession.cs:1192-1196, 1456-1511` | ① 弱网抖动重传的旧批次 `REPLAY_RESP` 在单次 `DrainPackets(128)` 循环内因 `maxGot < reqCursor` 被误判为“无进展”，连到 3 包会**误触发 `_replayAbortedClipped` 永久掐死正常追帧**；② `safeBufferCapFrame` 按 `+1600` 卡下一批起始帧，导致 900 帧整批尾部最多 699 帧超 `1800` 滑窗被丢弃重拉 |
| **BUG-P1-04** | **P1** | 雷区 2：待补发投降 | `WemobaLanSession.cs:1006-1080, 1270`<br>`WemobaLanLockstepDriver.cs:124-132` | 断网瞬间投降（`SURRENDER`）0 秒立即打开 `ResultFrame`，玩家在重连完成前点“继续”回大厅会触发 `OnDeInit -> ResetOnlineState -> ClearPendingEndMatch()`，**直接抹掉待补发 `END_MATCH_REQ`** |
| **BUG-P1-05** | **P1** | 雷区 3：3D 选人聊天与召唤师技能 | `WemobaLanNativeRoomUI.cs:2316-2478, 2518-2523`<br>`Assembly-CSharp.dll` (`PVPHeroTalentSkillChooseCtrl::Awake`, `singleInit`) | `UI_PVPHeroSelect` 退回大厅缓存不销毁：① `1901`（单技能）↔ `1902/1913/1914/1908`（双技能）跨局切换时本地第 2 个召唤师技能框显隐锁死在首次打开的模式；② 退联机进离线单机人机时，联机 `chatBtn / chatView / fastChat` 残留在单机 3D 选人界面 |
| **BUG-P1-06** | **P1** | 雷区 5：全面屏与 JNI 运行时 | `LanHooks.cs:99, 294-390, 1954-1964` | ① `_androidCutoutApplied` 锁死仅冷启动执行 1 次，弹出软键盘输房号/打字聊天或切后台返回后系统状态栏/手势条重现不再恢复沉浸全屏（且 `AndroidJavaClass/Object` 未 `Dispose`）；② `RefreshNonBattleFullscreenOnResize` 漏刷主页 `MainMenuCtrl`、`RankMainUICtrl` 与登录页 `LoginCtrl` |
| **BUG-P2-01** | **P2** | 雷区 1：置灰恢复边界 | `WemobaLanNativeRoomUI.cs:2211-2249`<br>`Assembly-CSharp.dll` (`HeroHeadCtrl::SetHeadEnable`) | 原生 `SetHeadEnable` 与 `BeOtherSelected` 在 `BattleServerLogicCtrl.matchType == 8`（克隆 `1914`）首行直接 `ret` 短路；若房间内原地切至 `1914`，`RestoreAllTeammateGrayedHeroIcons` 移除字典记录却无法解灰 |
| **BUG-P2-02** | **P2** | 雷区 1：自动避重选皮肤 | `WemobaLanSession.cs:412-429` | `EnsureDefaultHeroSelectedForRoom` 读取 `HeroSkinMgr.GetUseSkinId` 未做 `IsValidSkinForHero` 校验 |
| **BUG-P2-03** | **P2** | 雷区 4：AXML 通用完备性 | `patch_manifest.py:166-195` | `remap_chunks` 未重映射 `ResXMLTree_node` 公共头偏移 `+12` 的 `comment` 索引（实测当前底包全部 248 个 chunk 均为 `0xFFFFFFFF` 故零影响，补齐更完备） |

---

## 二、5 大高危雷区逐项深度审计、行号实证与最小修法

### 雷区 1：同队防撞英雄（双端联动边界）

#### 1.1 `[BUG-P1-01]` 换边/加房/开局绕过同队防重（`room_manager.ts` + `WemobaLanDetRandom.cs`）
- **精确代码位置**：
  - `wemoba-lan/server/src/room_manager.ts:1385-1411`：仅在 `handleSelectHero` 校验了同队 `other.heroId === candidateHeroId`（且正确豁免了 `room.mapId === 1914` 克隆模式）。
  - `wemoba-lan/server/src/room_manager.ts:1158`（`handleJoinRoom`）：直接写入 `heroId: sanitizeNonNegInt(req.hero_id, 0)`，未检查分配到的 `team` 是否已有队友占用该英雄（而客户端 `SendJoinRoomNow` 在 `WemobaLanSession.cs:666` 入房前尚不知队友阵容，默认带上次/初始 `#22` 发包）。
  - `wemoba-lan/server/src/room_manager.ts:1342-1359`（`handleSwitchTeam`）：红方玩家选 `#38` 后点“一键换边”或点蓝方空位切入蓝方（此时蓝方房主也是 `#38`），`player.team` 变为 `1` 但 `player.heroId` 仍保留 `38` 并向全房广播 `ROOM_STATE`。
  - `wemoba-lan/server/src/room_manager.ts:1594-1606`（`handleStartMatch`）与 `wemoba-lan/client-patch/runtime/WemobaLanDetRandom.cs:544-563`（`ResolveMatchRosterDeterministically` Pass 0）：双端开局结算阵容时均只对 `heroId === 0` 补位，对两个 `heroId > 0` 且撞车的同队真人**原样放行**！
- **恶果**：
  1. 换边产生同队双 `#38` 快照后，原蓝方房主点“开始选人”触发 `EnsureDefaultHeroSelectedForRoom(snap)`（`WemobaLanNativeRoomUI.cs:2026`），因 `IsHeroPickedByTeammate(snap, 38)` 看到新换过来的队友也是 `38`，**原房主自己选定的英雄反而被强制踢掉**；
  2. 若房主已在 3D 选人锁定 `#38` 并在队友换边/加房瞬间点“强制开局”，非克隆 5v5 对局内会直接生成 **2 个同队相同英雄**。
- **最小修法**：
  - 在 `room_manager.ts` 新增辅助方法 `private isHeroTakenOnTeam(room: Room, team: TeamId, heroId: number, excludePlayerId: string): boolean`（当 `room.mapId === 1914 || room.mapId === 1908 || heroId <= 0` 返回 `false`）：
    1. `handleJoinRoom`（`L1158`）：若 `isHeroTakenOnTeam(room, team, reqHeroId, playerId)` 为真，入房初始 `heroId` 与 `skinId` 置 `0`；
    2. `handleSwitchTeam`（`L1344`）：换到新 `player.team` 后若 `isHeroTakenOnTeam(room, player.team, player.heroId, player.playerId)` 为真，重置 `player.heroId = 0; player.skinId = 0; player.ready = false;`；
    3. `handleStartMatch`（`L1594`）及客户端 `WemobaLanDetRandom.cs:553`：在非 `1914`/非 `1908` 模式下维护 `humanTeamUsed`，若后序槽位（未 `ready` 或后加入者）与同队前序真人 `heroId` 重复，自动走确定性补位分配不重复英雄。

#### 1.2 `[BUG-P1-02]` 毫秒级同时点同一英雄被拒后，败方 3D 舞台不回滚且丢阶段信号
- **精确代码位置**：
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:2678-2685`（`Tick`）& `L2559-2561`（`HandleHeroSelectConfirm`）
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:717-737`（`RequestSelectHero`）& `L1264-1268`（`case MsgType.ERROR`）
  - `wemoba-lan/server/src/room_manager.ts:1395-1409`（`handleSelectHero`）
- **实证链路**：
  - 队友 A、B 在同一 RTT 内点击英雄 `#38`：B 端本地已调用 `ctrl.SelectHeroFuc` 切出 `#38` 的 3D 模型，并将 `_lastObserved3DHeroId` 与 `WemobaLanSession.SelectedHeroId` 均改为 `38`。
  - 服务端先处理 A，随后对 B 返回 `ERROR("HERO_ALREADY_PICKED")` 并在 `room_manager.ts:1408` 直接 `return`（同包里的 `summoner_skill_2` 等字段也被一并丢弃，且未回推 `ROOM_STATE`）。
  - B 端 `WemobaLanSession.cs:1264` 收到 `HERO_ALREADY_PICKED` 仅弹 Toast 即 `return`；后续收到 A 的 `ROOM_STATE` 时，虽然列表中 `#38` 被置灰、左侧槽位头像仍显示 B 的旧英雄，但**舞台中央 3D 模型一直卡在已被 A 抢走的 `#38`**（因 `_lastObserved3DHeroId == 38`，`Tick()` 认为无变化），B 直接点“锁定出战”会被反复拦截报错。
- **最小修法**：
  - 在 `WemobaLanNativeRoomUI` 新增 `ResolveLocalStageHeroConflict()`，在 `WemobaLanSession.cs:1266` 收到 `HERO_ALREADY_PICKED` 时，以及 `RefreshHeroSelectStage`（`WemobaLanNativeRoomUI.cs:2489`）发现 `!amIReady && roomMapId != 1914 && ctrl.heroModel != null && IsHeroPickedByTeammate(snap, ctrl.heroModel.heroId)` 时调用：优先切回服务端快照中自己的 `me.HeroId`（若 `> 0` 且未冲突），否则遍历 `ctrl.heroList` 自动 `SelectHeroFuc` 切到首个未被队友占用的英雄，并重发一次 `RequestSelectHero(..., false, PickingHeroViaNativeUI ? 1 : 0)`。

#### 1.3 `[BUG-P2-01]` & `[BUG-P2-02]` 置灰恢复与默认选人核验结论
- **常规 5v5 / 1908 大乱斗 / 1914 克隆切换核验**：
  - `1914` 克隆模式下，`room_manager.ts:1388`、`WemobaLanSession.cs:365` 与 `WemobaLanNativeRoomUI.cs:2257` 三处均判断了 `mapId == 1914`，**不会误禁同队重复**；
  - `1908` 大乱斗下默认传 `heroId = 0`（随机出战），`IsHeroPickedByTeammate` 对 `heroId <= 0` 返回 `false`，若玩家手动点列表自选英雄则正常走同队防重，逻辑合理；
  - `EnsureDefaultHeroSelectedForRoom` 遍历 73 名有效英雄目录（同队最多 4 名队友），绝不会卡死或选出无效 `heroId`（仅建议在 `WemobaLanSession.cs:420` 校验 `WemobaLanDetRandom.IsValidSkinForHero(item.HeroId, savedSkin)`，记为 `BUG-P2-02`）。
- **隐藏陷阱 `[BUG-P2-01]`**：反汇编 `Assembly-CSharp.dll` 中 `HeroHeadCtrl::SetHeadEnable`（RVA `0x165d2a`）与 `PVPHeroIconCtrl::BeOtherSelected`（RVA `0x1ba51c`）发现，两者首行均有 `if ((int)BattleServerLogicCtrl.matchType == 8) return;`！一旦在 `matchType == 8` 状态下调用 `RestoreAllTeammateGrayedHeroIcons`（`WemobaLanNativeRoomUI.cs:2211-2249`），`_teammateGrayedIconIds.Remove(icKey)` 会删掉追踪键但原生解灰被跳过。建议在 `RestoreAllTeammateGrayedHeroIcons` 与 `SyncHeroSelectTeammateForbidVisuals` 解灰分支中直接补调 `if (ic.icon != null && ic.icon.gameObject != null) PauseEffect.MakeGray(ic.icon.gameObject, false); if (ic.selectedObj != null) ic.selectedObj.SetActive(false);`。

---

### 雷区 2：断线重连 `REPLAY_REQ` / `REPLAY_RESP` 与待补发投降（双端协议闭环）

#### 2.1 裁剪空包（`from_frame = 0, frame_count = 0, has_more = false`）核验 —— 正常不崩、不死循环
- 对照 `room_manager.ts:2204-2234`、`protocol.ts:776-826`、`LanProtocol.cs:356-380` 与 `WemobaLanSession.cs:1456-1511`：
  - 服务端裁剪后固定输出 11 字节合法头（`effectiveFrom = 0`, `latest`, `packedCount = 0`, `hasMore = 0`）；
  - 客户端 `DecodeReplayRespPayload` 返回非空 `List`（`Count == 0`），无空指针；连续 3 次（间隔 `0.8s`，共约 `1.6s`）后置 `_replayAbortedClipped = true`，`SendReplayReq`（`WemobaLanSession.cs:861`）首行拦截后续请求，无死循环。

#### 2.2 `[BUG-P1-03]` 弱网抖动重传包导致正常大批量追帧**误触发无进展熔断** + 滑窗上限少扣单批帧数
- **精确代码位置**：`wemoba-lan/client-patch/runtime/WemobaLanSession.cs:1192-1196, 1464-1509`
- **真 Bug 1（误熔断）**：
  - 移动网络卡顿 ~2.4s 时，`StepLockstepFrames` 每 `0.8s` 重发了 3~4 次相同的 `SendReplayReq(101, 0)`；网络恢复瞬间，4 个 `REPLAY_RESP(101..1000, hasMore=true)` 随同一波 TCP 数据到达，在 `PollNetwork` 的 `DrainPackets(_drainScratch, 128)` 单次 `for` 循环中**连续同步处理**（中间不会穿插执行 `TryConsumeServerFrame` 来清零 `_replayNoProgressCount`）：
    1. 第 1 包命中 `reqCursor = 101`，立即调用 `SendReplayReq(1001, 0)` 将 **`_lastReplayReqFromFrame` 改写为 `1001`**；
    2. 同一循环内的第 2、3、4 个旧重传包（`minGot=101, maxGot=1000`）对比新的 `reqCursor = 1001` 时，`maxGot >= reqCursor` 为 **`false`**！`_replayNoProgressCount` 在同一毫秒内连加 3 次直达 `MAX_REPLAY_NO_PROGRESS_RETRIES (3)`，**直接误判为“历史帧已裁剪”永久锁死 `_replayAbortedClipped = true`**，导致明明正在正常追帧的对局彻底卡死！
- **真 Bug 2（滑窗溢出丢帧重拉）**：
  - `WemobaLanSession.cs:1487`：`uint safeBufferCapFrame = LastExecutedFrame + (uint)(MAX_FRAME_BUFFER_AHEAD - 200);`（即 `+ 1600`），但 `L1488` 用下一批**起始帧** `(maxGot + 1u) <= safeBufferCapFrame` 判断是否立刻拉下一批 `900` 帧。当 `maxGot - LastExecutedFrame == 1500` 时立即拉取的下一批会覆盖到 `LastExecutedFrame + 2400`，超出 `BufferServerFrame`（`L1205`）的 `LastExecutedFrame + 1800` 上限，导致后 600 帧被客户端静默丢弃、待追帧驱动跑到缺口处再二次重拉。
- **最小修法**：
  1. 在 `WemobaLanSession.cs:1482` 之前优先识别并忽略**旧游标重传包**：`if (list.Count > 0 && maxGot < reqCursor) break;`（既不误加 `_replayNoProgressCount`，也不重复发请求）；若 `list.Count == 0 && !hasMore && latest >= reqCursor`（服务端明确发回 `historyClipped` 空包），可直接或经计数熔断；
  2. 将 `L1487` 的 `MAX_FRAME_BUFFER_AHEAD - 200` 改为 `MAX_FRAME_BUFFER_AHEAD - 900`（与服务端 `maxReplayFramesPerResp = 900` 对齐，确保整批 900 帧全部落入 `1800` 帧缓冲上限内）。

#### 2.3 `[BUG-P1-04]` 断网瞬间投降后点结算页“继续”会立刻清空 `_hasPendingEndMatch`，导致服务端收不到投降结算
- **精确代码位置**：
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:1022-1053, 1058, 1270-1281, 1368-1410`
  - `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:124-132`
- **实证链路**：
  - 若玩家停留在结算界面不动直至 TCP 重连成功，`RECONNECT_RESP`（`WemobaLanSession.cs:1368-1410`）配合服务端 `handleReconnect`（已恢复 `player.connected = true, player.session = session`）-> `handleEndMatch`（`room_manager.ts:2324-2377`）**可以正常结束对局**。
  - **致命缺口在于退出结算页时序**：投降（`SURRENDER`）不播放 8 秒爆水晶动画，本地 **0 秒直接弹出 `ResultFrame`**（见 `WemobaLanSession.cs:1024` 注释）。断网/切网恢复通常需要 2~6 秒，玩家看到结算页后 1~2 秒内点“继续”退回主菜单，场景卸载立刻执行 `WemobaLanLockstepDriver::OnDeInit()`（`L130`）-> `WemobaLanSession.ResetOnlineState("OFFLINE (READY)")`（`L1058`）-> **`ClearPendingEndMatch()` + `IsOnlineGame = false` + `RoomCode = ""`**，重连与待补发的 `END_MATCH_REQ` 当场被全部抹除！
  - 另：若重连成功时其他玩家已先结算退房使房间销毁，补发的 `END_MATCH_REQ / LEAVE_ROOM_REQ` 会收到 `ROOM_NOT_FOUND` 错误包，而 `case MsgType.ERROR`（`WemobaLanSession.cs:1270`）仅对 `reqType == MsgType.RECONNECT_REQ` 做了屏蔽，会漏弹英文错误 Toast。
- **最小修法**：
  1. 将待补发结算抽为独立于局内 `ResetOnlineState` 的轻量投递结构（含 `_pendingEndMatchRoomCode` 与 `15s` 超时截止时间 `_pendingEndMatchDeadline`）：`OnDeInit() -> ResetOnlineState()` 时**若 `_hasPendingEndMatch == true` 且未超时，不调用 `ClearPendingEndMatch()`**，让 `PollNetwork` 在大厅后台静默完成最后一次 `RECONNECT_REQ -> END_MATCH_REQ + LEAVE_ROOM_REQ`（仅在收到响应、`ROOM_NOT_FOUND`、超时、或玩家主动 `RequestCreateRoom/RequestJoinRoom` 时清除）；
  2. `WemobaLanSession.cs:1270` 将 `reqType == (int)MsgType.END_MATCH_REQ || reqType == (int)MsgType.LEAVE_ROOM_REQ` 一并纳入静默忽略（不弹 `ROOM_NOT_FOUND / NOT_IN_ROOM / INVALID_ROOM_STATE` Toast）。

---

### 雷区 3：3D 选人聊天按钮与召唤师技能（全模式边界）

#### 3.1 `[BUG-P1-05]` 跨局缓存复用 `UI_PVPHeroSelect` 导致：① `1901` ↔ 双技能模式第 2 召唤师技能槽锁死；② 联机聊天按钮污染离线单机
- **精确字节码与源码实证**：
  - 反汇编 `PVPHeroSelectEntryLogic::Exit()`（RVA `0x1c7b5e`）确认其调用 `UIManager.Instance.DisableInterface("UI_PVPHeroSelect", null, false)`（`isDestroy = false`），在未切战斗场景的退房重进或跨模式切换中，`UI_PVPHeroSelect` 实例全程驻留复用。
  - **问题 A（第 2 个召唤师技能槽位显隐锁死）**：
    - 反汇编 `PVPHeroTalentSkillChooseCtrl::Awake()`（RVA `0x1c7bc0`, `IL_0035..IL_0072`）确认：底部本地玩家的 2 个召唤师技能选择按钮 `ItemCtrlList[0..1]` **仅在 `Awake()` 首次实例化时判断一次 `BattleServerLogicCtrl.iMapID == 1901`** 来决定 `ItemCtrlList[1].gameObject.SetActive(false/true)`！
    - `WemobaLanNativeRoomUI.SyncOnlineHeroSelectSummonerSkills`（`WemobaLanNativeRoomUI.cs:2338-2478`）只同步了左侧队友列表上的小图标 `ctrl.HerosTalentSkillCtrl.mTeamSkillList`，**完全没更新 `ctrl.TalentSkillChooseCtrl.ItemCtrlList[1]`**！
    - 结果：玩家先建/进一次 `1901`（5v5 小图，单召唤师技能）进 3D 选人后退回大厅，再建/进 `1902`（大图）/ `1913`（无限火力）/ `1914`（克隆）/ `1908`（大乱斗），**右下侧自己的第 2 个召唤师技能按钮永久消失无法更换**；反过来先开 `1902` 退回再开 `1901`，`1901` 选人界面却多出第 2 个召唤师技能框。
  - **问题 B（退出联机打离线单机人机时 UI 污染）**：
    - 联机进 3D 选人时，`EnsureOnlineHeroSelectChatControls`（`WemobaLanNativeRoomUI.cs:2316-2336`）设了 `ctrl.chatBtn.inRoom = true; ctrl.chatBtn.Show(); ctrl.chatView.Show(); ctrl.fastChat.Show();`。
    - 反汇编 `PVPHeroSelectCtrl::singleInit()`（RVA `0x1c3070` 全文）确认：**原版单机初始化函数完全没有隐藏 `chatBtn`、`chatView`、`fastChat`**！而玩家退房去打离线单机人机时，`OnHeroSelectShown`（`WemobaLanNativeRoomUI.cs:2520`）因 `!WemobaLanSession.IsOnlineRoom` 直接 `return`，导致离线单机选人界面残留联机聊天输入框和快捷短语按钮。
  - **其余项核验（正常无空指针）**：
    - `EnsureNonZeroPvp5v5CountForTalentUI`（`WemobaLanSession.cs:343-356`）将 `dw5V5Count == 0 || > 1000` 修正为 `1u`：既绕过了 `PVPHeroSelectCtrl::OnShow @ IL_0042` 的 `dw5V5Count == 0 -> HideTalentSkill()` 新手隐藏分支，又保持 `<= 1000u` 不破坏 `BattleCreator::UpdateHeroPos` 确定性出生点，对离线单机同样正向无害；
    - `1v1` / `3v3` 下 `LanHooks.OverrideIsOpenTalentSkillSystem`（`LanHooks.cs:1645`）返回 `0` 且 `SyncOnlineHeroSelectSummonerSkills`（`L2345`）对 `teamSize < 5` 调用 `HideTalentSkill()`，左侧小图标与底部面板均无 `NullReferenceException` 或越界。
- **最小修法**：
  1. 在 `OnHeroSelectShown`（`WemobaLanNativeRoomUI.cs:2520`）当 `!WemobaLanSession.IsOnlineRoom` 时，执行离线清理后再 `return`：隐藏 `chatBtn`（并置 `inRoom = false`）、`chatView`、`fastChat`，并按当前 `BattleServerLogicCtrl.iMapID != 1901` 刷新一次 `ctrl.TalentSkillChooseCtrl.ItemCtrlList[1]` 显隐；
  2. 在 `SyncOnlineHeroSelectSummonerSkills`（`WemobaLanNativeRoomUI.cs:2345`）中同步刷新 `ctrl.TalentSkillChooseCtrl`：`teamSize < 5` 时隐藏 `TalentSkillObj`，`teamSize >= 5` 时执行 `ctrl.TalentSkillChooseCtrl.ShowTalentSkillBaseOnIDIP()` 并强制设置 `ItemCtrlList[1].gameObject.SetActive(roomMapId != 1901)`。

---

### 雷区 4：包 2 `patch_manifest.py` 二进制 AXML 与 `repack_apk.py` / `sign_apk.py` 对齐深查

1. **`StringPool` 插入属性名后的全 Chunk 字符串索引 `+K` 重映射逐字节核查 —— 实包 100% 零损坏（附 1 项 `P2` 通用头补强）**：
   - 复查 `patch_manifest.py:166-195` (`remap_chunks`) 与 `L349-360`：新插入的 3 个 `ResourceID` 属性名（`usesCleartextTraffic`、`resizeableActivity`、`extractNativeLibs`）精确插在 `old_rmap_len (33)` 处，使 `0..32` 原资源属性索引保持不变，`>= 33` 的普通字符串索引统一 `+3`。
   - 逐类型核查：
     - `START_NAMESPACE (0x0100)` / `END_NAMESPACE (0x0101)`：`prefix (@16)`、`uri (@20)` 已完整重映射；
     - `END_ELEMENT (0x0103)`：`ns (@16)`、`name (@20)` 已完整重映射；
     - `CDATA (0x0104)`：`data (@16)` 及 `typedValue.dataType (@23) == 0x03 (TYPE_STRING)` 时的 `typedValue.data (@24)` 已完整重映射；
     - `START_ELEMENT (0x0102)`：`ns (@16)`、`name (@20)`，每个属性的 `ns (+0)`、`name (+4)`、`rawValue (+8)` 及 `atype (+15) == 0x03 (TYPE_STRING)` 时的 `aval (+16)` 已全部重映射；且 `write_start_element_attrs`（`L206-254`）严格按 `ResourceID` 升序排列属性并重算了 1-based `idIndex / classIndex / styleIndex`。
   - **`[BUG-P2-03]` 通用头 `comment` 字段提示**：每个 XML 节点块头 `ResXMLTree_node` 在偏移 `+12` 处有 `uint32 comment` 字符串索引，`remap_chunks` 未重映射该字段。实测解包底包 `v55`（248 个 chunk）与 `out/wemoba-lan-pkg2-a17-fullscreen-signed.apk`（254 个 chunk）确认**所有 chunk 的 `comment` 均为 `0xFFFFFFFF (NO_INDEX)`**，故当前 APK 完全无误；建议在 `remap_chunks` 循环首行顺手加上 `comment` 重映射以防未来输入带 XML 注释的清单。
2. **4 个补齐 `android:exported` 的组件取值合理性核查 —— 完全合理**：
   - `com.tencent.tmgp.gods.UnityPlayerNativeActivity` -> `true`：含 `MAIN/LAUNCHER` 与 `VIEW` scheme，主入口必须为 `true`；
   - `com.tencent.tauth.AuthActivity` -> `true`：含 `BROWSER/VIEW (tencent1104520095)`，符合手 Q SDK 回调语义（本包不依赖手 Q 登录，`true/false` 均安全）；
   - `com.tencent.android.tpush.XGPushReceiver` -> `false`：旧信鸽推送广播接收器，设为 `false` 既满足 Android 12+ 安装校验，又封死外部伪造广播攻击面；
   - `com.tencent.msdk.dns.HttpDnsCache$ConnectivityChangeReceiver` -> `false`：网络状态监听接收器，设为 `false` 最小权限且无副作用。
3. **签名后 `out/wemoba-lan-pkg2-a17-fullscreen-signed.apk` 对齐实测 —— 100% 4 字节对齐**：
   - 实测读取已签名产物 `wemoba-lan-pkg2-a17-fullscreen-signed.apk`：
     - `resources.arsc`：`compress_type = 0 (ZIP_STORED)`，`header_offset = 582156297`，`extra_len = 3`，**`data_offset = 582156344`（`582156344 % 4 == 0`）**，全包 `ZIP_STORED` 未对齐条目数为 **0**；
     - `sign_apk.py` 仅在原 ZIP 条目区末尾追加 `META-INF/*` 并在 Central Directory 之前插入 4096 字节对齐的 `APK Sig Block 42`，绝不移动前方任何条目的起始偏移；
     - `AndroidManifest.xml`（22,484 字节）实跑 `patch_manifest.py --verify` 全绿通过。

---

### 雷区 5：包 2 `ApplyAndroidFullscreenAndCutout` & `RefreshNonBattleFullscreenOnResize` 运行时安全性

1. **`UnityEngine.dll` 反射 `GetStatic` 重载核查 —— 无 `AmbiguousMatchException`、无 AOT 泛型崩溃**：
   - 用 `monodis` 反汇编底包 `UnityEngine.dll` 实证：
     - `AndroidJavaClass` 自身**未声明任何 `GetStatic` 方法**（仅 3 个构造/初始化方法）；
     - 基类 `AndroidJavaObject` 仅声明了**唯一 1 个名为 `GetStatic` 的方法**：`public instance !!FieldType GetStatic<FieldType>(string fieldName)`（另一受保护内部方法名为 `_GetStatic<FieldType>`）。
   - `LanHooks.cs:303` 调用的是 `typeof(AndroidJavaObject).GetMethod("GetStatic", new Type[] { typeof(string) })`，精确匹配该唯一方法，且 `MakeGenericMethod(new Type[] { typeof(AndroidJavaObject) })` 参数为引用类型 `AndroidJavaObject`（在 Unity 4.7 Mono 2.0 Android JIT 环境下引用类型泛型实例化 100% 安全，且 `monodis --methodspec` 校验为 0 跨模块 `MethodSpec`）。
   - `ApplyAndroidFullscreenAndCutoutOnUiThread` 通过 `activity.Call("runOnUiThread", new AndroidJavaRunnable(...))` 切到 Android 主 UI 线程后再用纯 `AndroidJNI` 操作 `Window` / `DecorView` / `WindowInsetsController`，每个局部 JNI 引用都在 `finally` 中 `DeleteLocalRef` 并伴随 `ClearPendingJniException()`，线程模型正确。
2. **`[BUG-P1-06]` 沉浸全屏单次锁死失效、JNI 包装对象未 `Dispose` 与 `RefreshNonBattleFullscreenOnResize` 漏刷组件**：
   - **隐患 A（软键盘/切后台后沉浸全屏不恢复）**：`LanHooks.cs:296-300` 用 `_androidCutoutApplied = true` 将 `ApplyAndroidFullscreenAndCutout()` 锁死为整个 App 生命周期只跑 1 次。玩家在输入 6 位房间号、输入开房口令、房间/局内打字聊天调起软键盘，或切后台回游戏时，Android 系统会清除 `IMMERSIVE_STICKY` / `WindowInsetsController.hide` 状态重新露白边或状态栏/导航条，此后永不重申全屏。同时 `L302, L309` 创建的 `AndroidJavaClass unityPlayer` 与 `AndroidJavaObject activity` 未调用 `Dispose()` 释放 JNI GlobalRef。
   - **隐患 B（异步展开挖孔区后主页顶栏与排行抽屉未重刷）**：
     - **安全性确认**：`RefreshNonBattleFullscreenOnResize`（`LanHooks.cs:322-390`）仅在 `BattleUitls.CurrentBattle == null` 且 `Screen.width / Screen.height` 发生变化时才执行（常规帧与进战斗切场景帧在 `L330` 两次整数比较即返回，零开销、零局内误触发）；其调用的 `AdaptNonBattleFullScreenWidget`（`L1486`）严守“不放大背景 `BoxCollider`”红线，**绝不会重现大厅按钮点不动的问题**。
     - **漏刷缺陷**：`runOnUiThread` 在 Android UI 线程异步生效 `SHORT_EDGES` 使 `Screen.width` 变宽（如从 `2280` 变为 `2400`）时，若首帧已加载出登录页或主大厅，`RefreshNonBattleFullscreenOnResize`（`L375-386`）只刷新了 `MainEntryCtrl` 和 `MoneyBarCtrl`，**漏刷了主页左上角顶栏 `MainMenuCtrl`（`AdaptMainMenuTopBar21x9`）、主页左侧排行榜抽屉 `RankMainUICtrl`（`AdaptRankDrawer21x9`）以及登录页 `LoginCtrl`（`ApplyLoginVersionNotice`）**，导致这三处控件停留在挖孔展开前的旧坐标。
   - **最小修法**：
     1. 去掉永久锁死的 `_androidCutoutApplied`，改为 `ReassertAndroidFullscreenAndCutout(bool force)`（节流最小间隔 `1.0s`）：在冷启动、`Screen.width/height` 改变、以及 `WemobaLanRoomOverlay` 的 `OnApplicationFocus(true)` / `OnApplicationPause(false)`（覆盖切后台返回与部分机型软键盘收起焦点恢复）时重申全屏；并将 `unityPlayer` 与 `activity` 放入 `using (...)`（或在 `finally` 调 `.Dispose()`）零泄漏释放 GlobalRef。
     2. 在 `RefreshNonBattleFullscreenOnResize()`（`LanHooks.cs:385` 后）补齐：
        - `MainMenuCtrl[] menus = UnityEngine.Object.FindObjectsOfType(typeof(MainMenuCtrl)) as MainMenuCtrl[];` -> 逐个调 `AdaptMainMenuTopBar21x9`；
        - `RankMainUICtrl rank = UnityEngine.Object.FindObjectOfType(typeof(RankMainUICtrl)) as RankMainUICtrl;` -> 调 `AdaptRankDrawer21x9`；
        - `LoginCtrl login = UnityEngine.Object.FindObjectOfType(typeof(LoginCtrl)) as LoginCtrl;` -> 调 `ApplyLoginVersionNotice`。
