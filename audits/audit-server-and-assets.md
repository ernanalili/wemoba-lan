# 全项目 Bug 深度核查报告（第 2 路：前后端协议一致性、服务端安全并发与资产/首页模块）

**审计范围**：严格只读核查（未修改任何项目源码）
- 服务端：`wemoba-lan/server/src/*.ts`、`Dockerfile`、`docker-compose.yml`
- 客户端协议与会话：`wemoba-lan/client-patch/runtime/LanProtocol.cs`、`WemobaLanSession.cs`、`WemobaLanSocket.cs`、`WemobaLanDetRandom.cs`、`WemobaLanLockstepDriver.cs`、`WemobaLanNativeRoomUI.cs`、`WemobaLanRoomOverlay.cs`
- 首页动态背景：`wemoba-lan/hd-map/home_bg_switcher/WemobaHomeBgSwitcher.cs`、`INTEGRATION.md`
- 高清地图脚本：`wemoba-lan/hd-map/scripts/restore_original_hd.py`、`hdscenes_textures.py`
- 资产实证核验：只读比对 `game-adventure-v55-merged-a16.apk`

---

## 一、核心结论总览

| 维度 | 状态 | 关键发现数 |
| :--- | :--- | :--- |
| `MsgType` 数值映射 (`0x01 ~ 0x33`) | ✅ 全部一致 | 0 个不匹配 |
| 二进制帧头 / 锁步帧 / 40B `comm_sync_struct` (`cmd_id=21`) | ✅ 字节序一致 | 1 个 P1 重放死循环风险、1 个 P1 截断静默吞错 |
| JSON 控制协议字段交叉核对 | ❌ 存在严重缺陷 | **2 个 P0**（`summoner_skill_2` 漏解析、`create_secret` 缺失）、2 个 P1 |
| 服务端安全、并发与内存泄漏 | ⚠️ 存在中/高危漏洞 | **1 个 P0/P1**（无凭证顶号劫持 + `RECONNECT_REQ` 无防暴破）、3 个 P1、1 个 P2 |
| 英雄池与首页 10 张背景资源 | ✅ 物理包 100% 实证 | 56 英雄 / 109 非默认皮肤 / 10 张 `UI_BG_*` 零缺失；1 个客户端兜底列表隐患 |
| 首页动态背景切换模块 (`WemobaHomeBgSwitcher.cs`) | ⚠️ 未集成且存在 v1 遗留 | **1 个 P0**（反射过期字段）、2 个 P1（回调/弹窗遮挡）、1 个 P2 |
| 高清地图脚本 (`hd-map/scripts/`) | ✅ 整体稳健 | 1 个 P1（原子写/边界校验）、2 个 P2 |

---

## 二、P0 致命 / 协议不匹配 / 高危漏洞

### [P0-1] `LanProtocol.ParseRoomSnapshot` 漏解析 `summoner_skill_2`，导致房主切入 3D 选人界面时其他玩家无法自动跟随
- **位置**：
  - `wemoba-lan/client-patch/runtime/LanProtocol.cs:74`（定义了 `SummonerSkill2 = 0`）
  - `wemoba-lan/client-patch/runtime/LanProtocol.cs:414-432`（`ParseRoomSnapshot` 未读取 `summoner_skill_2`）
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:395`（上报 `req["summoner_skill_2"] = RoomHeroSelectSignal`）
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:283`（判断 `bool hostInHeroSelect = (hostView != null && hostView.SummonerSkill2 == 1);`）
  - `wemoba-lan/server/src/room_manager.ts:721-726, 1165`（服务端已正常保存并下发 `summoner_skill_2`）
- **复现路径**：房主建房 → 好友入房 → 房主点击「开始选人」进入 3D 选人界面 → 服务端下发含房主 `summoner_skill_2: 1` 的 `ROOM_STATE` → 好友客户端收到后 `hostView.SummonerSkill2` 仍为默认值 `0`，**不会自动跳转**至 3D 选人界面。
- **根因与修复**：`ParseRoomSnapshot` 遗漏字段映射；在 `LanProtocol.cs:424` 附近补上：
  ```csharp
  pv.SummonerSkill2 = GetInt(p, "summoner_skill_2", 0);
  ```
  （长期建议在服务端与客户端单独新增显式 `ui_phase` 字段，避免复用 `summoner_skill_2`。）

### [P0-2] 客户端完全缺失 `CREATE_ROOM_SECRET` (`create_secret`) 传参能力
- **位置**：
  - `wemoba-lan/server/src/room_manager.ts:508-518`（启用 `CREATE_ROOM_SECRET` 后强校验 `req.create_secret`）
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:279-293`（`SendCreateRoomNow` 未发送 `create_secret`）
  - 全局核查 `wemoba-lan/client-patch/` 中 `create_secret` 零命中。
- **复现路径**：服务端部署时设置环境变量 `CREATE_ROOM_SECRET=xxx` → 客户端点「创建房间」→ 必返 `[INVALID_CREATE_SECRET] 需要正确的开房口令`，客户端无任何输入或读取途径。
- **根因与修复**：客户端与服务端安全策略未同步落地；在 `WemobaLanSession` 增加 `CreateSecret`（可经 `PlayerPrefs` 或 `PVPRoomTips` 快捷指令设置）并在 `SendCreateRoomNow` 中按非空写入 `req["create_secret"]`。

### [P0-3] `RECONNECT_REQ` 无防暴破限流 + `JOIN_ROOM_REQ` / `RECONNECT_REQ` 任意 `player_id` 顶号劫持
- **位置**：
  - `wemoba-lan/server/src/room_manager.ts:624-642`（`handleJoinRoom` 仅凭 `room_code` + `player_id` 直接 `bindSessionToExistingPlayer` 踢掉旧连接）
  - `wemoba-lan/server/src/room_manager.ts:868-905`（`handleReconnect` 未调用 `isIpRateLimited` 或 `recordAuthFailure`，且同样无身份凭证）
  - `wemoba-lan/server/src/server.ts:242-252`（HTTP `GET /rooms` 完整返回所有活跃房间的 `room_code` 和 `players[].player_id`）
- **复现路径**：
  1. 攻击者通过 `GET /rooms`（若误暴露）或枚举获得 `room_code` 与任意玩家的 `player_id`；
  2. 发送 `RECONNECT_REQ { room_code, player_id }`；
  3. 服务端立即 `oldSession.close()` 踢掉正常玩家，并将新连接绑定至该槽位（甚至可借此接管房主权限）。
- **根因与修复**：
  1. 建房/加房响应签发随机会话令牌 `session_token`（`crypto.randomBytes(16).toString('hex')`），重连与顶号重绑必须校验 `timingSafeEqual(expectedToken, providedToken)`；
  2. 在 `handleReconnect` 首部补齐 `isIpRateLimited` 与失败时的 `recordAuthFailure`；
  3. `GET /rooms` 对外脱敏，隐藏完整 `player_id` 与 `room_code`（或仅返回聚合计数，需要明细时增加管理鉴权头）。

### [P0-4] `WemobaHomeBgSwitcher.cs` 反射依赖已删除的 v1 字段 `WemobaLanRoomOverlay._panelOpen`
- **位置**：
  - `wemoba-lan/hd-map/home_bg_switcher/WemobaHomeBgSwitcher.cs:526-548`
  - `wemoba-lan/client-patch/runtime/WemobaLanRoomOverlay.cs:1-50`（v2 已移除 `_panelOpen` 与所有大厅 OnGUI）
- **复现路径**：按 `INTEGRATION.md` 合入后，`_lanPanelOpenField` 恒为 `null`，`IsLanOverlayWindowOpen()` 恒返回 `false`。
- **根因与修复**：该模块仍基于 v1 旧版浮窗架构编写，尚未适配 v2 原生 NGUI 房间流程；应移除 `_panelOpen` 反射，改在 `BlockingModalInterfaces` 中加入新版原生弹窗 `"PVPRoomTips"`、`"PVPRoomWait"`。

---

## 三、P1 功能缺陷 / 状态错位 / 资源与内存风险

### [P1-1] 客户端忽略 `MATCH_INIT.mainland_play_type`，且默认 `map_id` 与服务端不一致
- **位置**：
  - `wemoba-lan/server/src/protocol.ts:68-86`：`1v1` (`map_id=1, playType=5`)、`3v3` (`map_id=1, playType=3`)、`5v5` (`map_id=1901, playType=9`)
  - `wemoba-lan/client-patch/runtime/LanProtocol.cs:83, 111, 403, 444`：默认 `MapId = 1902`
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:623` 与 `WemobaLanNativeRoomUI.cs:700`：硬编码 `teamSize == 1 ? 5 : (teamSize == 3 ? 7 : 11)`，完全未读取 `MATCH_INIT` 中的 `mainland_play_type`。
- **影响**：服务端/协议文档与客户端实际进图模式码不一致（3v3 `3 vs 7`、5v5 `9 vs 11`），排查线上问题或接入新客户端时易引发状态分叉。
- **修复**：统一以经实机验证的 `mainland_play_type` 枚举为准，同步 `protocol.ts` 与客户端 `ParseMatchInit`（补充解析 `mainland_play_type`、`player_num_id`、`stone_ids`）。

### [P1-2] `REPLAY_RESP` 截断/空包可能触发客户端死循环重放风暴
- **位置**：
  - `wemoba-lan/client-patch/runtime/LanProtocol.cs:316-339`（解析中途失败时静默 `break`，忽略 `fromFrame`）
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:685-693`（`if (hasMore && maxGot < latest) { _lastReplayReqTime = 0f; SendReplayReq(maxGot + 1, 0); }`）
- **复现路径**：若服务端返回 `has_more = 1` 且 `frame_count = 0`（或某帧解析失败导致 `maxGot` 未前进），客户端会无节流（`_lastReplayReqTime = 0f`）立即再次发送 `REPLAY_REQ(LastExecutedFrame + 1, 0)`，形成高频请求死循环。
- **修复**：增加 `if (hasMore && maxGot > LastExecutedFrame && maxGot < latest)` 严格前进判定，否则退避等待下一次节流窗口。

### [P1-3] `RECONNECT_RESP` 未恢复 `match_init`
- **位置**：`wemoba-lan/client-patch/runtime/WemobaLanSession.cs:544-570`
- **问题**：服务端 `room_manager.ts:908` 在 `RECONNECT_RESP` 中已下发完整 `match_init`，但客户端仅更新了 `CurrentRoom`，未在 `CurrentMatchInit == null` 时恢复。若后续补充“重登/进程重启续玩”，需从 `jd["match_init"]` 解析恢复。

### [P1-4] `END_MATCH_REQ` 缺少房主或一致性校验
- **位置**：`wemoba-lan/server/src/room_manager.ts:942-969`
- **问题**：任何在房玩家（不限房主）均可在 `LOADING` 或 `IN_BATTLE` 阶段发送 `END_MATCH_REQ` 立即终止全房对局并踢回大厅（且可伪造 `winning_team`）。
- **修复**：至少限制在 `LOADING` 阶段仅房主可中止，或要求超过半数存活人类玩家上报相同 `winning_team` 才结算（或在 10 人局仅作为房主管理指令/正常结算入口校验）。

### [P1-5] `frameHistory` 无字节级内存上限（`mem_limit: 256m` 下有 OOM 风险）
- **位置**：`wemoba-lan/server/src/room_manager.ts:1013`、`wemoba-lan/server/docker-compose.yml:8`
- **问题**：`frameHistory` 仅按 `maxFramesPerMatch = 54000` 帧数限制，未限制单房/全局缓冲字节数。高并发长局叠加 30 房间满载时可能触及 Docker `256m` 内存限制触发 OOM Kill。
- **修复**：按 `Buffer.byteLength` 维护滚动字节窗口（如单房上限 4~8 MB），或在 `maxReplayFrames` 超限时淘汰最早帧并标记 `earliestAvailableFrame`。

### [P1-6] `LanProtocol.cs` JSON 与数值解析边界保护不足
- **位置**：`wemoba-lan/client-patch/runtime/LanProtocol.cs:342-352, 369-405`
- **问题**：
  - `ParseJson` 未校验返回值 `IsObject` 也未内置异常捕获；
  - `GetInt` / `GetLong` 对 `double` 强转未防 `NaN`/`Infinity`/溢出；
  - `GetBool` 未兼容 `"true"`/`"false"` 字符串形式。
- **修复**：增加范围钳制与 `IsObject` 校验，确保 malformed JSON 在协议层即安全降级。

### [P1-7] `WemobaHomeBgSwitcher.cs` 异步回调忽略错误码与离页状态 + 顶栏锚点过期
- **位置**：
  - `wemoba-lan/hd-map/home_bg_switcher/WemobaHomeBgSwitcher.cs:395-451`（`OnLoadFinish` 忽略 `eCode`，且离开首页 `entry == null` 时仍覆写静态 `MainEntryCtrl.activityPrefab` 并继续链式触发 `_pendingKey` 加载）
  - `wemoba-lan/hd-map/home_bg_switcher/WemobaHomeBgSwitcher.cs:499`（死代码：`!_menuVisibleFlag && !entry.gameObject.activeInHierarchy`，后者在前文 487 行已提前返回）
  - `wemoba-lan/hd-map/home_bg_switcher/WemobaHomeBgSwitcher.cs:710`（仍按已不存在的 v1 顶栏「联机开黑」按钮坐标避让，且模块目前**尚未合入** `client-patch/runtime/`）
- **修复**：在 `OnLoadFinish` 首部校验 `eCode == ResProxy.ErrorCode.SUCCESS`；若当前已不在首页（`!IsHomeMainScreenStrictlyVisible()`），跳过实例化并延迟到下次 `OnMainEntryShow` 时再按 `PlayerPrefs` 加载；清理死代码并实机重新核定全面屏顶栏坐标。

### [P1-8] `hdscenes_textures.py` `repack` 缺少原子替换写与 `RGBA4444` 长度校验
- **位置**：
  - `wemoba-lan/hd-map/scripts/hdscenes_textures.py:305-320`（`decode_uncompressed_to_pil` 未校验 `len(raw_pixels) >= need`）
  - `wemoba-lan/hd-map/scripts/hdscenes_textures.py:636`（`out_bundle.write_bytes(saved_bytes)` 非原子写入，异常中断会留下损坏半包）
- **修复**：解码前检查 `len(raw_pixels) < need` 抛清晰异常；重封输出先写 `.tmp.<pid>` 再 `os.replace`。

---

## 四、P2 优化建议与一致性加固

1. **英雄池与资产实证核验结论（通过）**：
   - `server/src/hero_roster.ts` 共 **56 名英雄、109 个非默认皮肤**，经只读比对 `game-adventure-v55-merged-a16.apk`，所有 `assets/Res/H_R_<hero>_<default>.bytes` 与 `assets/Res/H_R_<hero>_<skin>.bytes` **缺失数为 0**，无重复 ID，前缀规律 100% 吻合。
   - `WemobaHomeBgSwitcher.cs` 的 10 张原版背景 `assets/Res/UI_BG_*.bytes` 在母包中 **缺失数为 0**。
   - **隐患**：`client-patch/runtime/WemobaLanDetRandom.cs:234` 的极端早调兜底列表 `{ 22, 23, 24, 25, 26, 27, 28, 29, 30, 31 }` 中，**`24, 25, 26, 27, 31`** 不在 `hero_roster.ts` 的 56 英雄实证池内，建议同步替换为已验证的英雄 ID。
2. **`server/src/room_manager.ts:127-141` `verifyCreateSecret` 长度侧信道**：
   - 长度不等时直接提前返回。可先对 `expectedSecret` 与 `provided` 做 SHA-256 哈希，再对定长 32 字节执行 `crypto.timingSafeEqual`。
3. **`server/src/server.ts:138-152` 超限连接先写错误再同步 `destroy()`**：
   - 部分 TCP 栈可能发送 RST 导致客户端收不到 `RATE_LIMITED` JSON。建议改为 `stream.end(errPkt)` 并加短超时 `unref()` 兜底销毁。
4. **`docker-compose.yml` 与 `Dockerfile` 加固**：
   - 镜像已采用多阶段构建、`node:22-alpine`、非 root `USER node`、无硬编码凭证与内置 `HEALTHCHECK`，安全性良好；建议 `docker-compose.yml` 补充 `read_only: true` 与 `security_opt: ["no-new-privileges:true"]`。
5. **`restore_original_hd.py:213` SDK build-tools 版本排序**：
   - `sorted(root.iterdir(), reverse=True)` 为字符串字典序，建议按数字版本元组排序（避免 `"9.x"` 优先于 `"35.x"`）。
6. **`restore_original_hd.py:390` `strip_padding_extra` 异常扩展截断**：
   - 遇到尾部非标准填充直接 `break` 丢弃，建议保留日志警告以便定位畸形扩展字段。

---

## 五、协议逐项核对矩阵（`protocol.ts` vs `LanProtocol.cs`）

| `MsgType` | 数值 | 服务端 | 客户端 | 结论 |
| :--- | :--- | :--- | :--- | :--- |
| `PING` / `PONG` / `ERROR` | `0x01 / 0x02 / 0x0F` | ✅ | ✅ | 一致 |
| `CREATE_ROOM_REQ` / `RESP` | `0x10 / 0x11` | ✅ | ⚠️ 缺 `create_secret` | 见 P0-2 |
| `JOIN_ROOM_REQ` / `RESP` | `0x12 / 0x13` | ✅ | ✅ | 安全见 P0-3 |
| `LEAVE_ROOM_REQ` / `RESP` | `0x14 / 0x15` | ✅ | ✅ | 一致 |
| `SWITCH_TEAM_REQ` | `0x16` | ✅ | ✅ | 一致 |
| `SELECT_HERO_REQ` | `0x18` | ✅ | ✅ | 见 P0-1（复用 `summoner_skill_2`） |
| `ROOM_STATE` | `0x1A` | ✅ | ❌ 漏解析 `summoner_skill_2` / `stone_ids` / `player_num_id` | 见 P0-1, P1-1 |
| `START_MATCH_REQ` | `0x20` | ✅ | ✅ | 一致 |
| `MATCH_INIT` | `0x21` | ✅ | ⚠️ 忽略 `mainland_play_type` | 见 P1-1 |
| `BATTLE_LOADED` / `BATTLE_START` | `0x22 / 0x23` | ✅ | ✅ | 一致 |
| `RECONNECT_REQ` / `RESP` | `0x24 / 0x25` | ⚠️ 无防暴破/无令牌 | ⚠️ 未恢复 `match_init` | 见 P0-3, P1-3 |
| `END_MATCH_REQ` / `MATCH_ENDED` | `0x26 / 0x27` | ⚠️ 缺权限校验 | ✅ | 见 P1-4 |
| `FRAME_INPUT` / `FRAME_BROADCAST` | `0x30 / 0x31` | ✅ | ✅ | 4B BE + 40B LE 逐字节一致 |
| `REPLAY_REQ` / `REPLAY_RESP` | `0x32 / 0x33` | ✅ | ⚠️ 前进判定风险 | 见 P1-2 |
