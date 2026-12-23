# 《全民超神》联机发版全量终审排雷报告（只读终审）

- **审计时间**：2026-12-22
- **审计范围**：
  - 客户端：`wemoba-lan/client-patch/runtime/*.cs`、`patcher/WemobaPatcher.cs`、`build.sh`
  - 服务端：`wemoba-lan/server/src/*.ts`、`docker-compose.yml`
  - 原版逆向对照：`game-adventure-v55-merged-a16.apk` (`Assembly-CSharp.dll` 只读反汇编)
- **源码改动**：**0 处**（严格只读终审）
- **终审总评**：**可发版（0 个 P0 阻断 Bug）**。此前审计的客户端/服务端 P0 与 P1 项已全部闭合，域名/IP 隐私脱敏 100% 通过。本次终审新发现 **1 处 P1 边界状态机隐患（`PVPRoomTipsCtrl` 取消未钩 `OnHide`）**、**2 处 P2 优化项（`WemobaHomeBgSwitcher` 悬浮按钮视觉污染 + `WemobaPatcher.cs` 脆弱索引写法）** 与 **1 处 P3 服务端观察项**，均附精确 `file:line` 与修复代码。

---

## 一、客户端终审逐项结论

### 1.1 已彻底闭合项（全量核验通过）
| 检查项 | 文件与位置 | 核验结论 |
| :--- | :--- | :--- |
| 默认域名切换与旧 IP 迁移 | `WemobaLanSession.cs:15-17, 118-140` / `WemobaLanSocket.cs:37, 66, 259` | 默认连接 `moba.920xingke.com:19100`，`PlayerPrefs["wemoba_lan_host"]` 为 `42.194.211.103` 时自动平滑迁移为域名，`SanitizeError` 对错误文本脱敏为 `"***"`。 |
| 域名/IP 隐私零泄露 | 全目录 `grep` 复查 | 仅 3 个非 UI 内部文件包含常量/脱敏替换，**所有 `ShowToast`、`StatusMessage`、`OnGUI`、`UILabel.text` 零泄露**。 |
| 开房口令（加入免口令） | `WemobaLanSession.cs:29, 145, 297-319, 558-566` / `WemobaLanNativeRoomUI.cs:96-112` | 口令持久化于 `PlayerPrefs["wemoba_lan_create_secret"]`，源码零硬编码；`INVALID_CREATE_SECRET` 清空旧口令并弹原生 `"PVPRoomTips"`，输入后自动重试；加入房间不传口令。 |
| P1-02 `REPLAY_RESP` 与帧缓冲上限 | `WemobaLanSession.cs:18, 520-539, 687-705` | `MAX_FRAME_BUFFER_AHEAD = 1800` 上限生效；严格推进条件 `hasMore && list.Count > 0 && maxGot > prevExecuted && maxGot < latest` 防止死循环请求风暴。 |
| P1-03 客机退出选人循环弹窗 | `WemobaLanNativeRoomUI.cs:29, 281-319, 560-585` | `_guestDismissedHeroSelect` 在客机退回后阻止 `ROOM_STATE` 立即强制拉回 3D 选人，在房主切回大厅或重新进房时复位。 |
| P1-04 Socket 并发与超时 | `WemobaLanSocket.cs:21-23, 68, 128-140, 224-252, 275-296, 405-417` | `_connectGen` 代际令牌、IPv4 优先 + IPv6 兜底 DNS、`CONNECT_TIMEOUT_MS = 5000`、Unity 2.0 兼容 `-1` 超时参数、`_outbox`/`_inbox` 上限保护与后台丢弃过期广播帧均已闭合。 |
| P1-05 & P2-03 结算状态保持与离房清理 | `WemobaLanSession.cs:426-475` / `WemobaLanNativeRoomUI.cs:321-329` | 结算期保留只读 `CurrentMatchInit` / `IsOnlineGame`；`ResetOnlineState` 清理 `_nextAutoReconnectTime` / `_lastReplayReqTime` 并联动 `OnLeftRoom()` 清理全部静态引用。 |
| P1-06 兜底槽位绑定 & 空指针保护 | `WemobaLanLockstepDriver.cs:122-130, 319-322` | 兜底分支显式绑定 `MySlot = 0; MyTeam = 1;`；`mLastInputCollection == null` 前置判空。 |
| P1-07 兜底英雄 ID 合法性 | `WemobaLanDetRandom.cs:225` / `WemobaLanSession.cs:847` | 均使用已验证可玩的 `{ 22, 23, 28, 29, 30, 33, 34, 35, 36, 37 }`，不含无效 ID `24/25/26/27/31`。 |
| P1-6 JSON 安全解析 | `LanProtocol.cs:307-395` | `ParseJson` 具备 `try/catch` 与 `IsObject` 守卫；`GetInt`/`GetLong`/`GetUInt`/`GetBool` 完整防 NaN/Infinity/越界并兼容字符串 bool。 |
| P2-01 / P2-04 / P2-06 | `WemobaLanRoomOverlay.cs:47-57` / `WemobaLanNativeRoomUI.cs:717-720` / `build.sh:207-210` | `OnApplicationPause` 暂停/恢复补帧、`IsLocalPlayerReadyInSnapshot()` 锁定防覆盖、`openssl` 缺失硬失败退出均已闭合。 |
| `WemobaHomeBgSwitcher` 空指针核查 | `WemobaHomeBgSwitcher.cs` 全文 | 所有 `MainEntryCtrl` / `MainMenuCtrl` / `UIManager` 访问均做了 null 与 `activeInHierarchy` 保护，未见崩溃级空指针。 |

---

### 1.2 新发现的客户端问题（精确 `file:line` + 修复代码）

#### [P1-NEW] `PVPRoomTipsCtrl` 缺少 `OnHide` 钩子：取消口令弹窗后残留 `WaitingForCreateSecret = true`
- **位置**：
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:89-112, 127-187`
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs:454-460`
- **实证分析**：
  - `OpenCreateSecretDialog()` 将静态标志 `WaitingForCreateSecret = true` 后弹出原版 `"PVPRoomTips"`。
  - `WemobaPatcher.cs:454-460` 仅钩取了 `PVPRoomTipsCtrl::OnShow(1)` 与 `PVPRoomTipsCtrl::EnterFuc(1)`，**未钩取 `OnHide(1)`**。
  - 若玩家在“输入开房口令模式”下点击**取消/关闭按钮**关闭弹窗，`WaitingForCreateSecret` 仍停留在 `true`。虽然通过 `LanHooks.OnClickJoinRoom()` -> `OpenNativeJoinRoomDialog()` 进入时会主动复位为 `false`（**该标准路径安全**），但任何其他路径直接重新启用 `"PVPRoomTips"` 或读取该静态标志都会发生状态串扰。
- **修复代码**：
  1. `runtime/LanHooks.cs` 增加：
     ```csharp
     public static void OnRoomTipsHide()
     {
         WemobaLanNativeRoomUI.WaitingForCreateSecret = false;
     }
     ```
  2. `patcher/WemobaPatcher.cs` 在 `H-00d` 增加：
     ```csharp
     InsertBeforeEveryRet(
         RequireMethod(roomTips, "OnHide", 1),
         ImportHook(mod, hooksType, "OnRoomTipsHide", 0),
         il => new Instruction[0]
     );
     ```

#### [P2-NEW] `WemobaPatcher.cs` `ApplyFeatureCArenaBotSkins` 索引隐式偏移（脆弱写法）
- **位置**：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs:727-745`
- **实证分析**：
  `il.InsertBefore(lIns[j], il.Create(OpCodes.Ldarg_2))` 后紧接 `lIns[j + 1].Operand = resolveArenaLineupSkin;`。因 `Mono.Cecil` 的 `Collection<Instruction>` 插入后元素后移，**当前产物字节码实际正确**，但若未来在此处调整插入顺序极易误改相邻指令。
- **修复代码**：
  ```csharp
  Instruction callIns = lIns[j];
  callIns.Operand = resolveArenaLineupSkin;
  il.InsertBefore(callIns, il.Create(OpCodes.Ldarg_2));
  ```

#### [P2-NEW] `WemobaHomeBgSwitcher.cs` 缺少加载代际令牌（极低概率跨实例切图竞态）
- **位置**：`wemoba-lan/client-patch/runtime/WemobaHomeBgSwitcher.cs:344-455`
- **实证分析**：
  `_loadingKey` / `_pendingKey` 已串行化并发请求，且 `OnLoadFinish` 校验了 `IsHomeMainScreenStrictlyVisible()`。但若玩家在离开再快速返回首页时，旧的异步回调恰逢回到首页才到达，可能覆盖新挂载请求。建议增加 `private int _loadGen;` 并在 `RequestSwitchToKey` 递增、回调内比对。

---

## 二、附加调研：去掉首页背景自绘悬浮窗的官方化替代方案

### 2.1 原版机制反汇编实证
对 `game-adventure-v55-merged-a16.apk` 中 `Assembly-CSharp.dll` 执行只读 `monodis` 反汇编实证：
- `MainEntryCtrl`（class line `814004`）持有 `public static GameObject activityPrefab` 与 `private static string activityPrefabPath`。
- `MainEntryCtrl::LoadMainUIGifConfig()`（line `815313-815426`）通过 `GameDataMgr.GetGameData<DataKey1, BackgroundGifDesc>()` 读取配置表 `BackgroundGifDesc` 的 `szPath`，并在冷启动时设置 `MainEntryCtrl::activityPrefabPath`。
- **结论**：《全民超神》官方原版首页 (`MainEntryCtrl` / `MainMenuCtrl`) 及原版设置界面 (`SystemSetingsCtrl`, line `966162`) **原本均不存在手动切换首页背景的 UI 按钮**。当前 `WemobaHomeBgSwitcher.OnGUI()`（`646-718`）在顶栏自绘的 `[背景:xxx]` / `[换>]` 悬浮窗与原版 NGUI 美术风格割裂。

### 2.2 三套 100% 贴合官方风格的替代方案
1. **方案 A（最推荐 · 零 UI 侵入、最原汁原味）**：**每次冷启动自动按序轮播 10 张原版动态背景**
   - 直接删除 `WemobaHomeBgSwitcher.cs` 中的整个 `OnGUI()` 与 `DrawPhysicalPixelDropdown()`（以及 `ProbeDynamicCjkFontIfNeeded`）。
   - 在 `ResolveSavedBgKey()` 中读取 `PlayerPrefs["wemoba_home_bg_idx"]`，每次冷启动自动 `+1` 对 `10` 取模并保存，让 `LoadMainUIGifConfig()` 直接返回当次轮播的原版背景 key。
   - 优点：首页 100% 回归官方纯净画面，零悬浮按钮、零遮挡、零全面屏触摸偏移风险。
2. **方案 B（交互最完整 · 原生 NGUI 风格）**：**收口进原版「设置」界面 (`SystemSetingsCtrl`)**
   - 删除首页 `OnGUI()` 悬浮窗，在 `SystemSetingsCtrl` 中复用现有原生行控件/开关位置，新增一项「首页背景：极光女神 (点击切换)」，点按循环切换 10 张并立即写入 `PlayerPrefs`、通知 `WemobaHomeBgSwitcher` 热切。
   - 优点：首页零杂物，保留随时手动选图能力且 100% 符合原版 UI 质感。
3. **方案 C（极简隐藏交互）**：**冷启动自动轮播 + 首页背景空白处双击切换**
   - 结合方案 A 的无悬浮窗纯净首页，仅在非模态弹窗打开状态下检测首页背景区域双击（或双指轻点）即顺切下一张并弹原版系统 `TipsMgr.ShowSysTips("已切换首页背景：雅典娜")`。

---

## 三、服务端终审逐项结论（`wemoba-lan/server/src/*.ts` & `docker-compose.yml`）

| 必查项 | 文件与位置 | 核验结论 |
| :--- | :--- | :--- |
| `RECONNECT_REQ` 限流 | `room_manager.ts:703-746` | 入口校验 `isIpRateLimited(session.clientIp, nowMs)`；`ROOM_NOT_FOUND` 与 `PLAYER_NOT_FOUND` 均调用 `recordAuthFailure` 计入窗口限流，防暴力枚举房号/玩家 ID。**闭合**。 |
| `END_MATCH_REQ` 权限校验 | `room_manager.ts:827-868` | `LOADING` 态仅 `hostPlayerId` 可中止；`IN_BATTLE` 态严格校验 `!player.isAi && !player.leftExplicitly && player.connected && player.session === session`，且校验 `match_id` 一致性。**闭合**。 |
| `frameHistoryBytes` 6 MiB 淘汰与 `handleReplayReq` 切片偏移 | `room_manager.ts:137, 796-825, 960-969` | 逐帧数学推演：初始 `earliestBufferedFrame = 1`、`frameHistory = []`；每 `shift()` 一帧同步扣减 `evicted.length` 并 `earliestBufferedFrame += 1`；切片 `start = Math.max(earliest, fromFrame)`、`end = toFrame === 0 ? latest : Math.min(toFrame, latest)`、`slice(start - earliest, end - earliest + 1)`。**无 off-by-one 越界 Bug**；单帧 > 6 MiB 极端情况下队列清空且 `length > 0` 守卫生效返回 `[]`。**闭合**。 |
| `verifyCreateSecret` 常量时间比对 | `room_manager.ts:116-133` | 双方先经 SHA-256 归一化为固定 32 字节摘要，再调用 `crypto.timingSafeEqual`，消除长度与逐字节时序侧信道。**闭合**。 |
| `GET /rooms` 脱敏 | `room_manager.ts:296-331` / `server.ts:276-288` | 仅输出 `mode`、`state`、`map_id`、`mainland_play_type`、`frame`、`buffered_frames`、`buffered_bytes`、`earliest_buffered_frame`、`human_count`、`online_human_count`、`ai_count`、`created_at`，**零泄露 `room_code`、`host_player_id`、`match_id` 及玩家昵称/ID**。**闭合**。 |
| `docker-compose.yml` 安全与内存约束 | `docker-compose.yml:1-31` | `mem_limit: 256m`、`read_only: true`、`no-new-privileges:true`、HTTP 监控仅绑定 `127.0.0.1:19101`、`CREATE_ROOM_SECRET` 由环境变量注入、日志 `10m x 3` 轮转。**闭合**。 |

### [P3-OBS] 服务端微瑕观察（非阻断）
- **位置**：`wemoba-lan/server/src/room_manager.ts:805-816`
- 当客户端断线极久、`fromFrame < room.earliestBufferedFrame` 时，`start` 被静默钳位为 `earliestBufferedFrame`，响应中不区分“正常无间隙”与“早期帧已被 6 MiB 淘汰”。当前不会崩溃，后续若需要可增加可选的 `truncated` 提示字段。
