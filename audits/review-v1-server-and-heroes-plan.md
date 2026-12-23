# 联机服务端二次深度体检报告 & 全英雄技能修复总施工单（v1）

- **审计日期**：2026-12-23
- **工作目录**：`/Users/xianjuchuxiawushuiqi/全民超神`
- **审计性质**：**100% 纯只读深度复查与总施工单汇编**（未修改任何 `.cs`、`.ts`、`build.sh`、`.apk` 或既有审计文件，未新增或运行任何测试脚本）
- **输入基线**：
  1. 联机服务端源码：`wemoba-lan/server/src/{config.ts, protocol.ts, room_manager.ts, server.ts, logger.ts, hero_roster.ts, index.ts}`、`wemoba-lan/server/{docker-compose.yml, Dockerfile}`
  2. 客户端联机运行时（只读对标）：`wemoba-lan/client-patch/runtime/{LanProtocol.cs, WemobaLanSession.cs, LanHooks.cs}`
  3. 全英雄 5 份已完成审计报告：`wemoba-lan/audits/{audit-tunshen-skills.md, audit-all-heroes-batch-1.md, audit-all-heroes-batch-2.md, audit-all-heroes-batch-3.md, audit-all-heroes-batch-4.md}`

---

# 上半部：联机服务端二次深度体检报告（分级清单）

## 一、服务端体检总体结论

逐行复查服务端全部 7 个 TypeScript 源文件（共 3,356 行）、容器编排配置（`docker-compose.yml` / `Dockerfile`）并与客户端 `LanProtocol.cs`、`WemobaLanSession.cs`、`LanHooks.cs` 做字节级协议交叉核验后，整体架构稳健：
- **`P0`（阻断级崩溃 / 帧同步分叉 Desync / 敏感明文泄漏 / 远程代码风险）**：**0 项**。全部 20 个 `MsgType` 操作码、大端 4 字节包头分包器、小端 40 字节 `comm_sync_struct` 二进制载荷及 JSON 核心字段双端 **100% 1:1 严丝合缝**；新合入的 `40s` 加载超时与局内 `battle_team` / `battle_all` 聊天快捷短语主链路逻辑正确，日志严守“零口令明文、零聊天正文”红线。
- **`P1`（高优实战隐患：多真人结算并发竞态弹错、高并发补帧内存撞 `256m` 容器上限、长断线重连 `REPLAY_RESP` 超客户端 1800 帧滑窗丢帧）**：**3 项**。建议在进入全英雄技能大修前先行做一次轻量联机收口修复。
- **`P2`（中低优边界打磨与配置一致性）**：**5 项**（`Dockerfile` 旧默认值残留、聊天频控跟连接未跟槽位、TCP 写缓冲背压阈值偏宽、`/rooms` 缺 `no-store` 头、`SELECT_HERO_REQ` 广播缺频控）。

### 服务端问题分级总表

| 编号 | 级别 | 涉及模块与行号 | 核心问题摘要 | 实战触发场景与影响 |
| :--- | :---: | :--- | :--- | :--- |
| **SRV-P1-01** | **P1** | `room_manager.ts:956-1025`<br>`WemobaLanSession.cs:974-985, 1060-1122` | 多真人同帧推爆水晶并发上报 `END_MATCH_REQ` + `LEAVE_ROOM_REQ` 竞态 | 第 2~10 名真人的 `END_MATCH_REQ` 晚到 1~50ms 时房间已回 `LOBBY` 或已销毁，服务端回 `ERROR`，客户端在胜利/失败结算动画上弹出 `"No active match in this room"` 错误 Toast |
| **SRV-P1-02** | **P1** | `room_manager.ts:207, 925-935, 1106-1114`<br>`docker-compose.yml:8` | `MAX_FRAME_HISTORY_BYTES = 6 MiB/房` 未限制帧对象数 + `.slice()` 临时大数组，与 `mem_limit: 256m` 冲突 | 空帧仅 `6B` 不触发字节淘汰，单房 `54,000` 帧 V8 `Buffer` 包装对象占 `~5.2 MB`；15~30 房满载峰值可达 `330~380 MiB`，存在触发 Docker `256m` OOM Kill 风险 |
| **SRV-P1-03** | **P1** | `protocol.ts:547-598`<br>`WemobaLanSession.cs:19, 1046, 1309-1323` | 服务端单包 `REPLAY_RESP`（`512 KB`，可装 `25,000+` 帧）远超客户端 `_frameBuffer` 滑窗上限 `MAX_FRAME_BUFFER_AHEAD = 1800` | 玩家切后台/断线超过 120 秒（`>1800` 帧）重连时，单包内 `1801` 帧后全被客户端静默丢弃，但 `maxGot` 仍推进至包尾，导致 `hasMore` 链式续拉跳空中间帧并浪费下行带宽 |
| **SRV-P2-01** | **P2** | `Dockerfile:21-22`<br>`LanProtocol.cs:111, 422` | `Dockerfile` 仍硬编码 `ENV LOAD_TIMEOUT_MS=20000` 与 `HEARTBEAT_TIMEOUT_MS=30000` | `docker compose` 部署因 `docker-compose.yml` 显式覆盖为 `40000/75000` 故正常；但脱离 compose 直接 `docker run` 会回退到旧版 `20s/30s` |
| **SRV-P2-02** | **P2** | `room_manager.ts:219, 774-865` | 聊天频控 `chatTimestampsMs` 挂在 `ClientSession` 而非 `RoomPlayer`，且未按 `room.state` 约束 `scope` | 恶意刷屏者断线重连换新 Session 可重置 5s/5条频控计数；`LOBBY` 可发 `battle_*`（客户端已防御无崩溃，服务端补齐状态校验更严密） |
| **SRV-P2-03** | **P2** | `server.ts:36, 78-92` | 单连接写缓冲上限 `MAX_SOCKET_BUFFER_BYTES = 2 MiB` 偏高 | 慢读/僵死连接在多房高并发下最多可积压数十至上百 MiB Socket 写缓冲，收敛至 `768 KiB ~ 1 MiB` 更稳妥 |
| **SRV-P2-04** | **P2** | `server.ts:345-351`<br>`hero_roster.ts:16-76` | `/rooms` 响应漏加 `Cache-Control: no-store`；`REAL_BOT_HERO_BY_ID` 未引用；非乱斗 AI 池仅含 56 名有皮肤英雄 | HTTP 代理可能缓存 `/rooms` 观测快照；17 名仅原皮英雄（含 `#90 吞神童子`、`#91..#102` 等）在常规匹配中不会作为 AI 人机登场 |
| **SRV-P2-05** | **P2** | `room_manager.ts:710-772` | `SELECT_HERO_REQ` 仅做日志 1s 节流，未对全房 `ROOM_STATE` 广播做发包频控 | 异常高频发包可在 10 人房产生 10 倍广播放大，建议加 `20 次/秒` 软限流 |

---

## 二、P1 / P2 深度实证与最小修复方案

### 2.1 `[SRV-P1-01]` 多真人同时上报 `END_MATCH_REQ` 结算竞态导致错误 Toast 遮挡胜利画面
- **逐行链路实证**：
  1. 联机对局由帧同步驱动，所有在线真人手机在**同一权威逻辑帧**判定基地水晶爆破并进入 `LanHooks.OnBattleComplete`（`LanHooks.cs:1110-1142`），随即调用 `WemobaLanSession.ReportEndMatch(winTeam, "BASE_DESTROYED")`（`WemobaLanSession.cs:974-985`），在数毫秒内几乎同时向服务端连续发送 `END_MATCH_REQ (0x26)` 与 `LEAVE_ROOM_REQ (0x14)`。
  2. 玩家 A 的 `END_MATCH_REQ` 先抵达 `RoomManager.handleEndMatch`（`room_manager.ts:956-1025`），调用 `finishMatchAndResetToLobby`（`L1142-1219`）将 `room.state` 重置为 `'LOBBY'`、`room.matchId = null` 并广播 `MATCH_ENDED (0x27)`；紧接着玩家 A 排队的 `LEAVE_ROOM_REQ` 抵达，将玩家 A 移出房间（若为 1v1 或其他玩家此前已离线，房间直接 `destroyRoom`）。
  3. 仅晚 1~50ms 抵达的玩家 B（当时尚未收到 `MATCH_ENDED`）发出的在途 `END_MATCH_REQ` 进入 `handleEndMatch`：
     - 若房间仍在 `LOBBY`，命中 `L965: if (room.state !== 'IN_BATTLE' && room.state !== 'LOADING')`，服务端记录 `WARN` 并下发 `MsgType.ERROR`（`code: "INVALID_ROOM_STATE"`, `message: "No active match in this room"`, `req_msg_type: 0x26`）；
     - 若房间已被销毁，命中 `requireBoundPlayer`（`L1331-1343`），下发 `MsgType.ERROR`（`code: "ROOM_NOT_FOUND"`, `message: "Bound room no longer exists"`, `req_msg_type: 0x26`）。
  4. 客户端 `WemobaLanSession.cs:1060-1122` 处理 `case MsgType.ERROR:` 时，虽然对 `ROOM_STATE`（`L1192`）、`MATCH_INIT`（`L1216`）、`BATTLE_START`（`L1227`）、`RECONNECT_RESP`（`L1234`）都加了 `if (MatchEndReported) break;` 守卫，**唯独 `case MsgType.ERROR:` 没有任何结算期守卫**，直接执行 `WemobaLanNativeRoomUI.ShowToast(errMsg)` 在水晶爆炸与胜负徽章画面上弹出英文报错提示。
- **最小修复方案**：
  - **服务端（`room_manager.ts`）**：在 `Room` 结构新增 `lastEndedMatchId: string | null`；当 `room.state === 'LOBBY'` 收到 `END_MATCH_REQ` 且 `req.match_id && req.match_id === room.lastEndedMatchId` 时，作为幂等重复结算包静默忽略（记 `DEBUG/INFO` 或不重复刷 `WARN`，不下发 `MsgType.ERROR`）。
  - **客户端（`WemobaLanSession.cs` `case MsgType.ERROR:`）**：当 `reqMsg == MsgType.END_MATCH_REQ || reqMsg == MsgType.LEAVE_ROOM_REQ`（或 `MatchEndReported == true` 且非新开房/加房请求）时静默忽略，不弹 Toast。

### 2.2 `[SRV-P1-02]` `REPLAY_REQ` 历史帧内存模型与 `docker-compose.yml` `256m` 限额碰撞
- **容量核算实证**：
  1. `room_manager.ts:207` 设 `MAX_FRAME_HISTORY_BYTES = 6 * 1024 * 1024`（单房 `6 MiB`），`config.ts:109` 允许 `maxRooms = 30`。
  2. `stepLockstepTick`（`room_manager.ts:1101-1114`）每 66ms 生成一个 `Buffer` 推入 `room.frameHistory`，并仅以裸字节总和 `room.frameHistoryBytes > 6 MiB` 作为淘汰条件。
  3. 静止或低频操作帧的 `broadcastPayload` 仅 `6 字节`（4B 帧号 + 2B 指令数 `0`）。一场 60 分钟满时长对局（`maxFramesPerMatch = 54000`）若平均每帧 `12 字节`，裸载荷仅 `648 KB`（远低于 `6 MiB` 阈值，**全程 0 淘汰**），但 `room.frameHistory` 数组内会驻留 **`54,000` 个独立 `Buffer` 实例**。在 Node.js 22（64 位 V8）中，每个小 `Buffer` 视图对象 + 数组槽位约占 `88~104 字节` V8 堆内存，单房对象头开销即达 `~5.2 MB`，30 房合计 `~156 MB`；若叠加强团战高频指令房（单房最多 `6 MiB` Slab 缓冲，30 房上限 `180 MiB`）+ Node 基础常驻内存 `~45 MB` + 并发 `REPLAY_RESP` `512 KB` 拼包缓冲，极端满载 RSS 可达 **`330~380 MiB`**，直接突破 `docker-compose.yml:8` 的 **`mem_limit: 256m`** 导致整个联机服容器被宿主机内核 OOM Kill。
  4. 此外，`handleReplayReq`（`room_manager.ts:925-928`）每次执行 `room.frameHistory.slice(start - earliest, end - earliest + 1)` 都会复制一份最长 `54,000` 元素的 JS 数组，而 `encodeReplayRespPayload`（`protocol.ts:563-577`）装满 `maxReplayChunkBytes = 512 KB` 就提前 `break`，尾部数万个元素的数组拷贝纯属浪费。
- **最小修复方案**：
  1. 在 `room_manager.ts` 增加帧数硬上限 `MAX_FRAME_HISTORY_FRAMES = 9000`（对应 15fps 下 **10 分钟**完整追帧窗口，远超 `abandonedMatchTtlMs = 120s` 无人弃赛销毁时间与实战断线重连时长），并将 `MAX_FRAME_HISTORY_BYTES` 收敛为 `3 * 1024 * 1024`（`3 MiB`），淘汰条件改为 `room.frameHistoryBytes > MAX_FRAME_HISTORY_BYTES || room.frameHistory.length > MAX_FRAME_HISTORY_FRAMES`；
  2. 将 `docker-compose.yml` 的 `mem_limit` 从 `256m` 放宽至 `512m`（即使 30 房全满也留有 2 倍以上安全裕度）；
  3. 为 `encodeReplayRespPayload` 增加 `(frames, startIdx, endIdx)` 索引区间参数，彻底移除 `room.frameHistory.slice(...)`。

### 2.3 `[SRV-P1-03]` 长断线重连 `REPLAY_RESP` 单包帧数超出客户端 `MAX_FRAME_BUFFER_AHEAD = 1800` 滑窗
- **跨端协议交互实证**：
  1. 客户端 `WemobaLanSession.cs:19` 设定 `MAX_FRAME_BUFFER_AHEAD = 1800`（120 秒滑窗），`BufferServerFrame`（`L1042-1056`）在 `fb.FrameNo > LastExecutedFrame + 1800` 时仅更新 `HighestReceivedFrame` 并直接丢弃帧数据以防客户端内存暴涨。
  2. 当玩家切后台或断线 **超过 120 秒**（例如落后 `3,000` 帧）重连并发出 `REPLAY_REQ(from, 0)` 时，服务端 `encodeReplayRespPayload` 按 `512 KB` 字节上限打包，单包即可塞入全部 `3,000` 帧（约 `36~60 KB`）并下发。
  3. 客户端 `WemobaLanSession.PollNetwork` 在同一帧内解析 `REPLAY_RESP`（`L1306-1324`）：循环调用 `BufferServerFrame(fb)` 时 `LastExecutedFrame` 静止不变，因此前 `1,800` 帧成功入队，第 `1,801 ~ 3,000` 帧**全部被 `BufferServerFrame` 静默丢弃**！
  4. 更关键的是：若落后帧数较大触发了 `hasMore == true`，`L1316` 的 `maxGot` 记录了被丢弃的包尾帧号，`L1319` 立刻发送 `SendReplayReq(maxGot + 1, 0)`，**直接跳空了刚刚被丢弃的 `[LastExecutedFrame + 1801 .. maxGot]` 区间**，直到后续 `WemobaLanLockstepDriver` 每渲染帧追赶 20 逻辑帧（约 1.5 秒后）撞上缺口才重新触发 `0.8s` 节流补拉。
- **最小修复方案**：
  - **服务端（`protocol.ts` `encodeReplayRespPayload`）**：增加单次响应帧数上限 `MAX_REPLAY_FRAMES_PER_RESP = 1500`（100 秒帧量，严格小于客户端 `1800` 滑窗），超出则置 `hasMore = true`；
  - **客户端（`WemobaLanSession.cs` `case MsgType.REPLAY_RESP`）**：`BufferServerFrame` 返回 `bool` 表示是否实际入队，仅在入队成功时推进 `maxGot`；若本包已触顶 `LastExecutedFrame + MAX_FRAME_BUFFER_AHEAD`，暂停立即链式 `SendReplayReq`，交由 `WemobaLanLockstepDriver` 消化滑窗后自动按需续拉。

### 2.4 `[SRV-P2-01 ~ SRV-P2-05]` 其余中低优细节改进清单
1. **`[SRV-P2-01]` 对齐 `Dockerfile` 与 `LanProtocol.cs` 默认超时常量**：
   - 将 `wemoba-lan/server/Dockerfile:21-22` 的 `LOAD_TIMEOUT_MS=20000`、`HEARTBEAT_TIMEOUT_MS=30000` 同步改为 `40000` 与 `75000`，消除直接 `docker run` 时的配置漂移；客户端 `LanProtocol.cs:111, 422` 的 JSON 缺省回退值 `20000` 一并对齐为 `40000`。
2. **`[SRV-P2-02]` 聊天频控绑定 `RoomPlayer` + 状态/作用域校验**：
   - 将 `chatTimestampsMs` 从 `ClientSession` 迁至 `RoomPlayer`（或在 `bindSessionToExistingPlayer` 时继承旧时间戳），防止重连绕过 5s/5条频控；
   - 在 `handleRoomChat` 中校验：`room.state === 'LOBBY'` 时若收到 `battle_team/battle_all` 自动归一化为 `'room'`（或拒绝），`room.state === 'IN_BATTLE'` 时拒绝 `'room'`。**红线提醒**：`req.hero_id` 必须保留客户端上报优先（因 `1908` 大乱斗模式下服务端 `player.heroId` 为 `0`，客户端靠 `ResolveLocalBattleHeroId()` 上报实际随机到的英雄以显示局内聊天气泡角色名）。
3. **`[SRV-P2-03]` 收敛 `server.ts:36` `MAX_SOCKET_BUFFER_BYTES`**：由 `2 * 1024 * 1024`（2 MiB）调为 `1024 * 1024`（1 MiB，仍为 `maxPacketBytes = 512 KiB` 的 2 倍，绝不误伤正常 `REPLAY_RESP`）。
4. **`[SRV-P2-04]` `/rooms` 补 `Cache-Control: no-store` 与 AI 英雄池说明**：
   - `server.ts:346` 的 `/rooms` 分支补上 `'Cache-Control': 'no-store'`（对齐 `/healthz` 与 `/stats`）；
   - `hero_roster.ts` 当前刻意只收录了 56 名“拥有至少 1 款非默认皮肤且有实体 `H_R_` 包”的英雄供常规模式 AI 补位穿皮肤展示（`1908` 大乱斗不受此限，走客户端全 73 英雄池）。若希望常规模式 AI 也能随机到 `#90 吞神童子` 等 17 名仅原皮英雄，可在全英雄技能修完后将这 17 名英雄（`nonDefaultSkins: []`）补入 `REAL_BOT_HERO_ROSTER`（`room_manager.ts:897` `skinPool[skinIdx] ?? chosenHero.defaultSkinId` 已天然兼容空数组回退原皮）。
5. **`[SRV-P2-05]` `SELECT_HERO_REQ` 增加轻量广播频控**：在 `ClientSession` 上限制 `SELECT_HERO_REQ` 每秒最多处理 `20` 次，超限静默丢弃或回 `RATE_LIMITED`，避免房间状态广播风暴。

---

## 三、专项重点核查放行清单（Verified Green）

1. **`40s` 加载超时（`loadTimeoutMs = 40000`）机制核验 —— 通过**：
   - `config.ts:89` 默认值 `40000`（范围 `500..180000`）与 `docker-compose.yml:19` `"40000"` 完全一致；`MATCH_INIT` 正确下发 `load_timeout_ms: 40000`。
   - **断线 vs 主动退房分流精准**：加载期某真人主动发 `LEAVE_ROOM_REQ` 时，`detachSessionExplicitly`（`L1294-1300`）置 `leftExplicitly = true`，若其余在线真人均已 `loaded` 则**立即提前开战**无需干等 40 秒；若某真人意外闪退/断网，`leftExplicitly` 保持 `false`，服务端等待满 40 秒给其重连机会（客户端重连收到 `RECONNECT_RESP` 处于 `LOADING` 且本地已加载完会自动补发 `BATTLE_LOADED`，见 `WemobaLanSession.cs:1265-1269`），超时后 `beginBattle(room, true)` 强制开战并在帧同步第 1 帧（满足 `autoAiGraceMs = 2000ms`）自动注入 `CMD_EXT_SET_AUTO_AI(t1=1)` 由 AI 接管掉线槽位。
2. **局内 `battle_team` / `battle_all` 聊天、快捷短语、频控与字符清洗 —— 通过**：
   - `sanitizeChatText`（`room_manager.ts:103-131`）使用 `for (const ch of cleaned)` 按 Unicode 码点迭代，严格清除控制字符与孤立 UTF-16 代理项（防非法 JSON/UTF-8），双卡上限 `120 字符 / 360 UTF-8 字节` 绝不劈裂 Emoji 代理对，与客户端 `WemobaLanSession.RequestSendRoomChat`（`L813-855`）1:1 对称。
   - `scope === 'battle_team'` 走 `broadcastJsonToTeam(room, player.team, ...)`（`L853-863`），TCP 物理层**仅向同队在线真人写包**，敌方客户端连抓包都无法窃听我方队内聊天与快捷信号；`LanHooks.OnRoomChatBroadcast`（`LanHooks.cs:633-812`）还在客户端做了二次 `chat.Team != WemobaLanSession.MyTeam` 校验与单人屏蔽列表 `OnlineChatMaskedRoleIds` 过滤，并同步驱动小地图信号与英雄头顶 `FastChatBubble` 气泡。
   - `logger.info('ROOM', 'room_chat', ...)`（`L825-839`）仅记录 `chars / bytes / scope / quickId / heroId`，**零聊天明文落盘**。
3. **房主掉线继承与幽灵房清理 —— 通过**：
   - `electNewHost`（`L1381-1416`）严格按 `在线优先 -> 加入顺序 joinedOrder -> 槽位号 slot` 选举新房主，且在 `LOBBY` 下自动将新房主置为 `ready = true`，避免新房主因原客机未准备态锁死开局按钮；
   - 全员战斗中掉线后任意一名非房主真人率先重连时，`bindSessionToExistingPlayer`（`L1243-1258`）检测到原房主离线会立即将 `hostPlayerId` 移交该在线真人并清除 `abandonTimer`；
   - `reclaimStaleSameIpLobbyGhosts`（`L424-468`）与 `LOBBY_IDLE_TTL_MS = 30min` 定时清扫彻底杜绝半开连接占满 `maxRooms = 30`。
4. **双端协议 1:1 字节级对齐核验 —— 20/20 Opcode 全绿**：
   - `protocol.ts`（`0x01, 0x02, 0x0F, 0x10..0x16, 0x18..0x1B, 0x20..0x27, 0x30..0x33`）与 `LanProtocol.cs:11-36` 完全一致；
   - `0x30 FRAME_INPUT`、`0x31 FRAME_BROADCAST`、`0x32 REPLAY_REQ`、`0x33 REPLAY_RESP` 的字节偏移、大端包长/帧号与小端 40B `comm_sync_struct`（`playerNumId = slot + 1`、`CMD_EXT_SET_AUTO_AI = 21`、`t1 = 1/0`）逐字节核对零偏差；
   - AI 召唤师技能 `1 + Math.floor(rng() * 3)`（`1..3`）与客户端 `WemobaLanSession.UnpackSummonerSkills`（`L256-262` `packed >= 1 && packed <= 9` 分支）完全兼容。

---

# 下半部：《全英雄技能修复总施工单》（4 批巡检 + 吞神童子核查汇总）

## 四、全英雄 100% 覆盖率与去重核验

### 4.1 覆盖率数学核验（零遗漏、零重复计数）
- **APK `HeroDesc` 全表基线**：共 `101` 行记录 = **`73` 名正式可玩英雄**（`HeroDesc.bHeroState == 0` ∩ `HeroCache::HasRosterPortrait` ∩ `assets/Res/H_R_<wID>_*.bytes` 三重校验 100% 吻合）+ `28` 条 `bHeroState == 2` 且无立绘包的怪物/废案测试条目。
- **4 批次切片拼合核验**：

| 审计批次文件 | 切片区间（按 `wID` 升序） | `wID` 范围与精确名单（共 73 名） | 英雄数 | 完全正常 | 检出缺陷 (`P0~P2`) |
| :--- | :---: | :--- | :---: | :---: | :---: |
| `audit-all-heroes-batch-1.md` | `[0 : 18]` | `22, 23, 27, 28, 29, 30, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44` | **18** | 6 | 12 |
| `audit-all-heroes-batch-2.md` | `[18 : 36]` | `45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62` | **18** | 3 | 15 |
| `audit-all-heroes-batch-3.md` | `[36 : 54]` | `63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79, 80` | **18** | 11 | 7 |
| `audit-all-heroes-batch-4.md` | `[54 : 73]` | `81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95, 96, 97, 98, 102` | **19** | 10 | 9 |
| `audit-tunshen-skills.md` | 专项深挖 | `90`（吞神童子 `gelumen`，与 Batch 4 中的 `#90` **已合并去重**） | *(并入 #90)* | — | *(并入 #90)* |
| **全量去重合计** | **`[0 : 73]`** | **覆盖全部 73 名可玩英雄（0 遗漏、批次间 0 重叠、#90 已去重）** | **73** | **30** | **43** |

- **30 名经字节码/配置表/XML 八维复核完全正常的英雄（无需任何技能改动）**：
  `#22 极光女神`、`#23 玉面剑魔`、`#29 冥王`、`#36 睡眠之神`、`#42 小爱神`、`#43 水之天使`、`#49 处女座星皇`、`#53 偷心魅魔`、`#55 海鲨之王`、`#64 机械姬`、`#65 蛇发魔女`、`#66 光速小子`、`#67 无双飞将`、`#70 月琴仙`、`#72 雷神之锤`、`#73 预言女王`、`#74 炼金皇后`、`#77 圣光女神`、`#78 维京龙骑`、`#79 鹰锋之忍`、`#81 电磁机皇`、`#82 永夜灯神`、`#83 恶魔之吻`、`#84 圣殿骑士`、`#85 虎威将军`、`#87 猩红之影`、`#89 兽灵守护`、`#92 巨蟹座星皇`、`#94 瘟疫术士`、`#96 神隐之界`。

### 4.2 跨批次评级口径统一校准（关键防误修说明）
由于 4 份分批报告独立审计，对以下 3 类跨英雄共性机制存在评级松紧差异。本总施工单**完整保留各批次检出的每一条原始记录（零删减）**，同时按真实战斗机制影响进行统一口径校准，防止过度修改误伤手感：
1. **「`EN_ATTR_NORMAL_VARIANT(59)` 强化普攻取消后摇无限连发」vs「普通普攻 `attack01` 正常走 A / 常规主动技能」**：
   - **真 `P1` 机制漏洞（共 6 位英雄：`#27, #50[attack02], #86, #88, #90, #102`）**：强化普攻变体 Buff 依赖 `QianYao_OVER (19)` / `BR_QianYao_Finish (12)` 核销，因 XML `bDynamicQianyao="False"` 且 `mWaitTimeDamage < mWaitTimeQianYao`，弹道飞出后秒接技能打断前摇会导致**强化 Buff 不消耗、单次技能连打多发高倍率强化普攻**。
   - **Batch 2 扫描命中的普通普攻 `attack01`（`#48, #50[attack01], #52, #57, #60`）与常规主动技能（`#48 skill022, #51 skilla03, #56 skilla03, #62 skilla01`）**：普通普攻不挂一次性变体消耗 Buff，弹道脱手后移动取消后摇属于 MOBA 标准**走 A（Orb-Walking）手感**；常规主动技能在 `PlaySkill @ IL_036D`（`t=0.00s`）已扣完 CD 和蓝耗，不存在白嫖连发。**施工铁律：仅对关联一次性 `QianYao` 消耗 Buff 的强化普攻变体技能在 `LogicEnterDamage` 补调 `LogicEnterQiaoYao()`，严禁全局篡改普通普攻 `attack01`，否则会毁掉全英雄走 A 手感！**
2. **「实际伤害/系数/暴击结算错误（真 `P1`）」vs「纯表头 `SkillDesc.bDamageType` 死亡回放标签撕裂（校准为 `P2`，但可同表顺手全修）」**：
   - Batch 2 与 Batch 3 将 `#45, #46, #47, #52, #54, #58, #59, #60, #62(2技能), #63, #68` 的纯表头 `bDamageType` 标签错配标为 `P1`，而 Batch 1/3/4 将完全同类的 `#30, #34, #35, #38, #40, #71, #75, #80, #91(PVE), #95, #97` 标为 `P2`。下表第五节将原报告所有 `P1` 项逐一列出不遗漏，并在施工架构上通过**同一套内存态 `MobaSkillData.damageType` 修正映射表**把全部 22 位英雄一次性对齐。
3. **`GetPositionRoleToward` 未实现 `rotToHit="True"` 朝向缺陷**：Batch 2 将 `#54 灵狐公主` 标为 `P1`，Batch 1/3/4 将同源的 `#33 暗影舞者`、`#69 圣剑女皇`、`#90 吞神童子`、`#97 刀锋少女` 标为 `P2`。引擎层 1 处 C# IL 补丁即可同时修复全部 **5 位英雄**。

---

## 五、按「严重度 × 改动面」分组归纳矩阵

> **工程落地约定**：APK 内的物理 `Tdr.bytes` 与 `skillflow.bytes` 为二进制归档包；为保持构建链极简可靠、零重打包大体积 Unity 资源包，以下属于「TDR 配置表」和「SkillFlow XML」改动面的修复，**均推荐在 `WemobaPatcher.cs` + `LanHooks.cs` 中以“表加载后内存态字段热修 / 技能流运行时节点参数修正钩子”实现**，与纯 C# IL 补丁同属确定性逻辑层，双端同版 APK 100% 零帧同步分叉。

### 5.1 三维全景分布矩阵

| 严重度 | 改动面 A：纯 C# IL 补丁（引擎/运行时钩子） | 改动面 B：TDR 配置表（内存态 `SkillDesc / SkillPhase / BuffDesc` 热修） | 改动面 C：SkillFlow XML（节点参数/连线或节点执行期钩子） |
| :--- | :--- | :--- | :--- |
| **P0 必修**<br>*(1 位英雄 / 1 组复合缺陷)* | **A-P0-1**：`MobaSkill::PlaySkill @ IL_008C` 在 `TriggerSkillCasting` 后复检眩晕/禁魔态并中止当次施法（配合修复 `#90 吞神童子` 2 技能未打断敌方当前施法） | **B-P0-1**：`#90 吞神童子` `BuffDesc[190200]` 封魔触发次数 `iTriggerParam1: 0 -> 1` 并在触发眩晕 `190201` 后立即移除 `190200`，根治 5 秒内无限连晕 | *(无)* |
| **P1 高优**<br>*(核心机制/数值/皮肤缺包，共覆盖 27 位原标 P0/P1 英雄)* | **A-P1-1**：`WemobaLanDetRandom` 拉黑无 `H_R_/H_T_` 资源包的皮肤 `10283`（`#28`）与 `10391`（`#39`）<br>**A-P1-2**：`ActorDisplayCtrl::GetReplaceSkinBuffActionPath` 皮肤 Buff XML 缺失自动回退原皮 `BuffDesc.szAction`（修 `#39 风暴天使` `10392/10393` 大招丢强制转向）<br>**A-P1-3**：`SNAttack::LogicEnterDamage` 对一次性强化普攻变体补调幂等 `LogicEnterQiaoYao()`（通杀 `#27, #50, #86, #88, #90, #102` 取消后摇连发漏洞）<br>**A-P1-4**：`DoHurtEffect::CalcHitValue` 公式抗性/穿透与负甲保护修正（修 `#33, #35, #37, #44`）<br>**A-P1-5**：`GetPositionRoleToward` / `TeleportNode` 实现 `rotToHit == true` 面向目标（通杀 `#54` 及 P2 同源 `#33, #69, #90, #97`） | **B-P1-1（真实结算/系数/暴击错误）**：<br>- `#40 功夫之神` 大招第 2/3 掌 `156% AD` 从 `iMagicCoe` 迁回 `iPhyCoe`<br>- `#98 小丑傀儡师` 大招 `1980300..302` `bDmgType: 0 -> 1`（法术结算）<br>- `#48 双子座星皇` `光耀 1480200..204` PVE/PVP 物法系数对齐<br>- `#27 地精之神` 被动炸弹 `1273000/01` 及溅射 Phase `bDmgType: 0 -> 1`<br>- `#90 吞神童子`(`印生花`)、`#91 野性之力`(`烈风旋杀`)、`#62 斯巴达`(`勇士之矛`) 物理技能禁意外暴击 `iCriCoe: 0 -> 1`（含 `#28 月光之箭`、`#41 旋风斩` 核正确认）<br>**B-P1-2（Batch 2/3 原标 P1 的表头 `bDamageType` 对齐）**：`#45, #46, #47, #48, #52, #54, #58, #59, #60, #62, #63, #68` | **C-P1-1**：`#90 吞神童子` 1 技能 `gelumen_skilla01_fire` Node 32 `<SetDirTransform>` 动态读取 `SkillDesc.iDist`（恢复 Lv1~Lv4 `4.5m -> 6.0m` 成长），并将隐身/强化普攻挂载点前移至冲刺起飞点 `mStartFlyOut`<br>**C-P1-2**：Batch 2 检出的高差值技能前摇节点复测核验（`#48 skill022`、`#51 skilla03`、`#56 skilla03`、`#62 skilla01`，确认无 Buff 残留则保持原样不动） |
| **P2 可选**<br>*(表现/回放标签/克隆模式进阶打磨)* | **A-P2-1**：`Transparent::OnStart` 防 `timeLen <= 0` 除零 `-Infinity/NaN`（通杀 `#33 暗影舞者`、`#90 吞神童子` 大招透明材质污染）<br>**A-P2-2（可选）**：`1914` 克隆模式 `SelfVarMgr` / `LayerAddbuff` 目标共享变量按施法者 `ActorId` 隔离（`#33, #71, #88, #90, #93`） | **B-P2-1**：`#41 圣战神` `圣盾打击` 伤害子技能 `1411001..04` 补齐 Lv1~Lv4 成长；`#76 精武掌门` `1760204` `iUseMode: 3 -> 1`<br>**B-P2-2**：其余 10 位英雄表头 `bDamageType` 死亡回放标签一并对齐（`#30, #33, #34, #35, #38, #40, #71, #75, #80, #95, #97`）<br>**B-P2-3（可选）**：`#90` 被动 `190000` 普攻命中触发防走 A 空刷 | **C-P2-1**：`#33 暗影舞者` & `#90 吞神童子` 大招 Node 2 `<Transparent>` `timeLen: 0 -> 1000`（消除 `0.066s~0.10s` 瞬移前闪现显形）<br>**C-P2-2**：`#46, #61, #56, #60` 位移/瞬移节点贴墙复测观察（零盲改） |

---

## 六、全部 P0 / P1 英雄缺陷逐项施工明细表（无遗漏全表）

以下逐一列出 5 份报告中所有 **P0 必修** 与 **P1 高优**（含 Batch 2/3 原标 P1 的全部条目，及紧耦合的 `#41` 零成长项）的英雄 ID、名称、技能、实战影响、改动面与最小修复思路：

### 6.1 `P0 必修` 清单（1 位英雄）

| 英雄 ID & 名称 | 涉及技能 / Buff / 节点 | 实战影响 | 改动面 | 最小外科手术修复思路 |
| :--- | :--- | :--- | :---: | :--- |
| **`#90` 吞神童子**<br>(`gelumen`) | 2 技能 `印生花`<br>(`1900200..204` / `Buff 190200 -> 190201`) | ① `Buff 190200` (`iBuffTime=50000`, `chRemovecnt=0`, `iTriggerParam1=0`) 在 5 秒封魔期内敌方每次放主动技能都会**无限重复触发 2 秒眩晕**（单技能可打出 4~6 秒连控）；<br>② `MobaSkill::PlaySkill @ IL_0087` 触发眩晕后未重检状态，**敌方触发眩晕的当次技能仍照常放出弹道/伤害** | **TDR 表热修 + C# IL 补丁** | ① 内存态将 `BuffDesc[190200].astEffects[0].iTriggerParam1` 设为 `1`，并在 `AddNewBuffOneShotLocal` 挂上 `190201` 后立即 `RemoveBuff(190200)`；<br>② 在 `MobaSkill::PlaySkill @ IL_008C`（紧随 `TriggerSkillCasting` 后）织入守卫：若施法者此刻已被置入 `VERTIGO(5)` 或 `DISABLE_ALL_SKILL(4)` 且当前技能非解控技能（`StatusChange == 0`），回收 `SkillInfoCarrier` 并中止本次 `PlaySkill` |

### 6.2 `P1 高优` —— 客户端资源/皮肤补丁兼容与强化普攻引擎机制类（9 位英雄）

| 英雄 ID & 名称 | 涉及技能 / 皮肤 / 节点 | 实战影响 | 改动面 | 最小外科手术修复思路 |
| :--- | :--- | :--- | :---: | :--- |
| **`#28` 精灵女神**<br>(`狄安娜`) | 皮肤 `10283` (`黄金精灵`)<br>+ 2 技能 `月光之箭` (`1280100..104`) | APK 缺失 `H_R_28_10283` / `H_T_28_10283` 资源包，但 `WemobaLanDetRandom` 仅校验 `GetSkinDesc != null`，联机随机槽位与离线人机抽中会导致加载页黑卡/空白立绘（另有 `P2`：2 技能 `iCriCoe=0` 可打出 232%+ AD 暴击） | **纯 C# IL/运行时补丁** (+ 可选 TDR) | 在 `WemobaLanDetRandom` 的 `IsValidSkinForHero` / `ResolveHeroSkins` / `GetOrBuildOwnedNonDefaultSkinsMap` 中显式排除无 `H_R_` 包的 `10283`（对齐服务端 `hero_roster.ts`）；确认是否将 `1280100..104` 的 `iCriCoe` 置 `1` |
| **`#39` 风暴天使**<br>(`拉斐尔`) | 皮肤 `10391` 缺立绘包；<br>皮肤 `10392/10393` 大招 `飓风之眼` (`Buff 139031/139032`) | ① 皮肤 `10391` 缺 `H_R_39_10391` 被随机池选中致加载黑卡；<br>② 女仆/圣洁之翼皮肤在 `SkinBuffReplaceDesc` 指向不存在的 `h_fengbao_skilla03_buff01_pifu02/03`，导致大招丢失 `<ActorFace bBackTo="True">` **权威强制背向转身控制**与头顶受控飘字 | **纯 C# IL 补丁** | ① `WemobaLanDetRandom` 同步拉黑 `10391`；<br>② Hook `ActorDisplayCtrl::GetReplaceSkinBuffActionPath`（或 `Buff::PlayBuffFlow`）：当皮肤替换的 Buff SkillFlow 路径在 `SkillFlowMgr` 中不存在时，自动回退至原皮 `BuffDesc.szAction` (`h_fengbao_skilla03_buff01`) |
| **`#27` 地精之神**<br>(`皮奇`) | 被动强化普攻 `皮奇的玩笑`<br>(`1273000/01`、`Buff 127201/203`、`H_dijingzhishen_Attack02_fire`) | ① `Attack02` 50% 随机到 `attack02` 分支时 `dmg=2000 < qy=2500` 且 `bDynamicQianyao=False`，炸弹飞出瞬间接技能取消后摇可**不消耗 Buff 无限连发范围炸弹**；<br>② 纯 AP 法师（法穿宝石），强化普攻与溅射 Phase `127300/01` 却配成 `bDmgType=0`（走敌方物理护甲，不吃法穿法吸） | **C# IL 补丁 + TDR 表热修** | ① 接入 `SNAttack::LogicEnterDamage` 强化普攻变体统一核销钩子（弹道生成即调幂等 `LogicEnterQiaoYao()`）；<br>② 内存态将 `1273000/1273001` 及 `SkillPhase[127300/127301]` 的 `SET_HURT.bDmgType` 由 `0` 改为 `1`（法术伤害），表头 `bDamageType` 同步设为 `1` |
| **`#86` 核金弹头**<br>(`aobama`) | 被动强化普攻 (`Buff 186001`、`h_aobama_normal_attack02`) | `bDynamicQianyao=False` 且 `dmg=2000 < qy=4000`（长达 0.20s 漏洞窗口），弹道出手后接技能或受控打断不消耗 `Buff 186001`，可连发多轮强化普攻 | **纯 C# IL 补丁** | 接入 `SNAttack::LogicEnterDamage` 强化普攻变体统一核销钩子（识别 `owner` 当前激活 `EN_ATTR_NORMAL_VARIANT` 消耗型 Buff 的变体普攻技能 ID 列表，出手即调 `LogicEnterQiaoYao()`） |
| **`#88` 天猿首领**<br>(`xingxing`) | 强化普攻 (`Buff 188032`、`tianyuanshouling_attack02_fire`) | `bDynamicQianyao=False` 且 `dmg=2500 < qy=3333`，在 `0.25s~0.33s` 窗口内接技能取消前摇可保留 `Buff 188032` 连续拍出多发强化普攻 | **纯 C# IL 补丁** | 同上，纳入 `SNAttack::LogicEnterDamage` 强化普攻变体统一核销白名单 |
| **`#90` 吞神童子**<br>(`gelumen`) | ① 1 技能 `步生花` (`1900100..104`、`gelumen_skilla01_fire`)<br>② 强化普攻 `步生花变体` (`1900105`、`Buff 190101`) | ① Node 32 `SetDirTransform` 写死 `mOffset=50000`（锁死 5.0m，吞掉 Lv3/Lv4 `5.5m/6.0m` 成长），且落地才给隐身/强化普攻，冲刺途中受控空耗 CD；<br>② `1900105` `dmg=1300 < qy=2500`，接 2/3 技能可单次 1 技能白嫖 2~3 发 `150% AD` + 叠标弹道 | **C# IL 补丁 + SkillFlow 钩子** | ① 在 `SetDirTransform::GetTargetPos` 对 `1900100..104` 动态采用 `skillData.iDist`（4.5m~6.0m），并在 XML 模板加载时将 Node 8 改接至 `HeroTimeMove(22).mStartFlyOut` 起飞即隐身；<br>② 将 `1900105` 纳入 `SNAttack::LogicEnterDamage` 强化普攻统一核销白名单 |
| **`#102` 机械哥布林**<br>(`Dijingjiqiren`) | 强化普攻 (`Buff 202201/202203`、`h_dijingjiqiren_attack02`) | `bDynamicQianyao=False` 且 `dmg=2333 < qy=4000`（0.17s 窗口），出手后接技能可保留强化普攻 Buff 连续多发 | **纯 C# IL 补丁** | 同上，纳入 `SNAttack::LogicEnterDamage` 强化普攻变体统一核销白名单 |
| **`#50` 精灵王子**<br>(`jinglingwangzi`) | 强化普攻变体 `h_jinglingwangzi_normal_attack02` (`2000 < 4000`) | Batch 2 检出 `normal_attack02`（`dmg=2000 < qy=4000`）与 `normal_attack01`（`2333 < 4000`）：若 `attack02` 绑定 `QianYao` 消耗型变体 Buff 则存在同源连发漏洞（`attack01` 为普通走 A 保持不动） | **纯 C# IL 补丁** | 核实 `#50` 关联 `EN_ATTR_NORMAL_VARIANT` Buff 移除条件，若为 `BR_QianYao_Finish` 则将 `#50` 变体普攻一并加入 `SNAttack::LogicEnterDamage` 核销白名单；**普通 `attack01` 严禁改动以保护走 A 手感** |
| **`#54` 灵狐公主**<br>(`yuhu`) | 2 技能 `闪避射击`<br>(`1540200..204`、`H_yuhu_skilla02_fire`) | ① Node 6 `<GetPositionRoleToward backOfHit="True" rotToHit="True">` 因引擎忽略 `rotToHit`，后跳闪避落地后朝向背离目标影响衔接走 A；<br>② 表头 `bDamageType=1` vs 效果 `bDmgType=0` 标签错配 | **纯 C# IL 补丁 + TDR 表热修** | ① 在 `GetPositionRoleToward::OnStart`（或下游 `TeleportNode` / 位移结束朝向计算）补齐 `rotToHit == true` 时朝向目标坐标（同时修复 `#33, #69, #90, #97`）；<br>② 表头 `bDamageType` 对齐为物理 |

### 6.3 `P1 高优` —— 伤害公式覆盖穿透/抗性失效与核心数值系数错列类（8 位英雄）

| 英雄 ID & 名称 | 涉及技能 / Phase / 公式 | 实战影响 | 改动面 | 最小外科手术修复思路 |
| :--- | :--- | :--- | :---: | :--- |
| **`#40` 功夫之神**<br>(`阿宝`) | 大招 `天罡地裂`<br>(`1400300..302`、`SkillPhase 140032..140037`) | 第 2、3 掌物理加成（PVP `72% + 84% = 156% AD`、PVE `99% + 115.5% = 214.5% AD`）被误填进 `iMagicCoe` 列，物理战士 `AP=0` 导致大招后两掌 **0% AD 加成**，核心终结爆发直接腰斩 | **TDR 表热修** | 内存态加载 `SkillPhase[140032..140037]` 后，将首条 `SET_HURT` 的 `iPhyCoe = iMagicCoe`、`iMagicCoe = 0`；同步修正 `1400100..104, 1400300..302` 表头 `bDamageType` 为物理 |
| **`#98` 小丑傀儡师**<br>(`moli`) | 大招 `傀儡冲撞`<br>(`1980300..302`) | 文案写明“造成法术伤害”，配 `iMagicCoe=3500/3800` + 法术吸血，但 `SET_HURT.bDmgType` 误填 `0`（物理），导致法师大招按敌方**物理护甲**结算，全套法穿宝石与法穿装对大招完全失效 | **TDR 表热修** | 内存态将 `SkillDesc[1980300..1980302]` 默认阶段 `astEffect[0].bDmgType` 由 `0` 修正为 `1`（法术伤害） |
| **`#33` 暗影舞者**<br>(`天舞`) | 1 技能 `窒息之刃` (`1330100..104`)<br>+ 被动 `涂毒` (`1331001/02`) | `szEffectFormula` 覆盖 `DamageCalculator::CalcHitValue()`：① `窒息之刃` 手写 `100/(tar.EN_ATTR_ARMOR+100)` 使**固定物穿与百分比物穿 100% 失效**，且目标护甲 `<= -100` 时**触发除零异常或负伤害**；② `涂毒` 文案写物理伤害却无护甲项，变成 **100% 无视护甲的真实伤害** | **TDR 表热修 + C# IL 补丁** | ① `窒息之刃` 将基础伤害 `120..300` 与 `iPhyCoe=6100, iCriCoe=1` 填回标准表字段，公式简化为 `hit.dmg * (10 - skill.hitnum) / 10`（天然享受全套物穿与负甲保护）；<br>② `涂毒` 在 `DoHurtEffect::CalcHitValue` 对标记为物理公式但未乘护甲的技能乘回标准 `ArmorCoe()` |
| **`#35` 狂暴泰坦**<br>(`咆哮之角`) | 普攻 `点敌人` 附带 `撕裂` 被动<br>(`1350000/1350001`) | 公式 `hit.dmg + att.Sp1*att.sp3 + att.Sp1*tar.EN_ATTR_HP/100` 将满层 `150 + 5% 目标当前生命` 拼在已算完护甲的 `hit.dmg` 之外，**100% 绕过护甲变成百分比真伤**，且打大小龙无伤害上限 | **纯 C# IL 补丁** | 在 `DoHurtEffect::CalcHitValue` 针对 `1350000/1350001` 将附加部分 `(formulaVal - hit.dmg)` 乘上 `DamageCalculator::ArmorCoe()`（并对非英雄 Boss/大小龙施加合理单次百分比附伤封顶） |
| **`#37` 众神之王**<br>(`宙斯`) | PVP 被动 `静电场`<br>(`1371001`) | 文案写 `6% 当前生命魔法伤害`（`bDmgType=1`），但公式 `tar.EN_ATTR_HP*600/10000` 直接覆盖 `CalcHitValue()`，**100% 无视魔抗、法术减伤与魔免状态**，实为 10m 瞬发百分比真伤且打龙无上限 | **纯 C# IL 补丁** | 在 `DoHurtEffect::CalcHitValue` 针对 `1371001` 检查目标魔免（`noMagicHurt`）并乘回标准法抗减免系数 `MagicArmorCoe()`（含施法者法穿计算），对大小龙加单次封顶 |
| **`#44` 邪火神**<br>(`洛基`) | 被动 `灼热火焰`<br>(`1441000/1441001`) | `bDmgType=1`（魔法灼烧），公式 `tar.EN_ATTR_MAX_HP/100+10` 直接覆盖 `CalcHitValue()`，**100% 无视魔抗、法术减伤与魔免状态**，且灼烧大小龙无上限 | **纯 C# IL 补丁** | 与 `#37` 共用同一处 `DoHurtEffect::CalcHitValue` 法术公式抗性修正助手：检查魔免并乘回 `MagicArmorCoe()`，对大小龙加单跳封顶 |
| **`#48` 双子座星皇**<br>(`shuangzidoushi`) | 2 技能 `光耀` (`1480200..204`) & `黑雾` (`1481200..204`) | `光耀` 0 级 PVE (`1480200`) 配 `iMagicCoe=9000, iPhyCoe=0`，而 PVP 1~4 级 (`1480201..204`) 突变为 `iPhyCoe=5400, iMagicCoe=0`（物法加成跨模式撕裂），且 `光耀/黑雾` 表头均为 `bDamageType=1` vs `bDmgType=0`（另有 `skill022` `0 < 5000` 前摇复测项） | **TDR 表热修** | 对照技能文案 `szDesc` 与定位（`bType=2` 物理战士），将 PVE `1480200` 统一为物理加成 `iPhyCoe`（与 `黑雾 1481200 iPhyCoe=9000` 对称），并将 `1480200..204, 1481200..204` 表头 `bDamageType` 对齐为物理 |
| **`#90` 吞神童子 / `#91` 野性之力 / `#62` 斯巴达之王** | `#90` `印生花` (`1900200..204`)<br>`#91` `烈风旋杀` (`1910200..204`)<br>`#62` `勇士之矛` (`1620100..104`) | 三者均为表头 `bDamageType=1`（法术）而效果层 `SET_HURT.bDmgType=0`（物理），且**漏填 `iCriCoe=1`（当前 `iCriCoe=0`）**，导致无暴击描述的常规物理技能在实战中可随机打出 **200%+ 物理暴击**（注：`#41 圣战神` `圣盾打击 1411001..04` 4 级锁死 `10+50%AD` 零成长及 `旋风斩` 暴击建议同批修正） | **TDR 表热修** | 内存态统一将 `#90` `1900200..204`、`#91` `1910200..204`、`#62` `1620100..104`（及 `#62 无畏冲锋 1620200..204`）表头 `bDamageType` 修正为物理，并将无暴击文案描述的物理技能 `iCriCoe` 统一设为 `1` |

### 6.4 Batch 2 & Batch 3 原报告列为 `P1` 的其余条目核对清单（表头标签撕裂 & 常规节点复测项，零遗漏）

| 原批次与英雄 | 涉及技能 / XML | 实质问题定性与校准说明 | 改动面 | 最小处理方案 |
| :--- | :--- | :--- | :---: | :--- |
| **Batch 2 / Batch 3 表头伤害标签错配（共 10 位英雄）**：<br>`#45 黑魔法之神` (`1450000/01` 普攻)、`#46 牛头人之神` (`1460200..04` 战争践踏)、`#47 矮人之神` (`1470200..04` 雷霆一击)、`#52 血刀酋长` (`1520300..02` 血刀风暴)、`#58 太阳神` (`1581010..14` 点燃)、`#59 海皇` (`1590200..04` 海皇碎击)、`#60 七海之王` (`1601020..22` 吞噬漩涡)、`#63 光芒狮王` (`1630300..02` 狮王咆哮 & `1631100..04` 传送)、`#68 寒冬之心` (`1680100..04` 碎石击；减速 Buff `168010..18` 实为移速减速非硬晕) | 见左列技能 ID | 实战扣血类型（`eff0.bDmgType`）、物法加成系数与禁暴击（`iCriCoe=1`，普攻 `iCriCoe=0`）**均已完全正确**；仅表头 `SkillDesc.bDamageType` 填反，导致死亡回放/统计面板伤害类型标签显示错误（实质影响等同 Batch 1/4 的 `P2` 标签撕裂） | **TDR 表热修** | 与全服其余表头标签撕裂英雄（`#30, #33, #34, #35, #38, #40, #71, #75, #80, #91, #95, #97`）合并进**同一张静态 `(skillId -> expectedDamageType)` 内存修正表**，在 `MobaSkillData` 初始化时一行代码无副作用对齐 |
| **Batch 2 普通普攻与主动技能静态前摇项（共 6 位其余英雄）**：<br>`#51 智慧女神` (`skilla03` `0<3300`)、`#52 血刀酋长` (`Attack01` `1999<2998`)、`#56 堕落天使` (`skilla03` `6000<10000`)、`#57 科技之神` (`attack01` `3330<3670`)、`#60 七海之王` (`normal_attack01` `2000<3000`)、`#62 斯巴达之王` (`skilla01` `2000<8000`) | 见左列 SkillFlow XML | 经交叉核对引擎 `MobaSkill::PlaySkill` 与 `SNAttack`：① `#52/#57/#60` 为普通普攻 `attack01`（不挂 `QianYao` 消耗 Buff），`dmg < qy` 属正常走 A 取消后摇窗口；② `#51/#56/#62` 为主动技能，起手 `t=0.00s` 已扣完 CD/蓝耗，被打断不返还 CD 亦不会重复白嫖 | **只读核验放行（零盲改）** | **保持原样不改 XML**，仅在木桩回归测试中顺手验证 `#51/#56/#62` 施法手感正常，坚决避免误伤普通走 A 与原版技能前后摇节奏 |

---

## 七、最安全的分批施工计划与防联机 Desync 铁律

为严防“一次性大改几十个英雄牵一发动全身、引入帧同步分叉（Desync）或破坏原有走 A 手感”，规划按以下 **5 个递进批次（Batch S -> Batch H1 -> Batch H2 -> Batch H3 -> Batch H4）** 推进，每批独立编译验证通过后再进入下一批：

### 第 0 批（`Batch S`）：联机服务端 + 客户端会话协议收口（先稳底座，零战斗逻辑改动）
- **施工内容**：
  1. 修复 **`SRV-P1-01`**（多真人并发 `END_MATCH_REQ` 幂等容忍 + 客户端 `case MsgType.ERROR` 结算态静默过滤，消除胜利画面错误弹窗）；
  2. 修复 **`SRV-P1-02` & `SRV-P1-03`**（服务端 `MAX_FRAME_HISTORY_FRAMES = 9000` + `3 MiB` + 消除 `.slice()` + 单包 `REPLAY_RESP <= 1500` 帧 + `docker-compose.yml` `mem_limit: 512m`；客户端 `REPLAY_RESP` `maxGot` 严格对齐 `1800` 帧滑窗）；
  3. 顺手收口 **`SRV-P2-01 ~ SRV-P2-04`**（`Dockerfile` `40000/75000`、`RoomPlayer` 级聊天频控、`1 MiB` 写缓冲背压、`/rooms` `no-store` 头）以及客户端 **`WemobaLanDetRandom` 拉黑缺立绘包皮肤 `10283` / `10391`**。
- **风险与回归验证**：100% 不触碰 `Battle` / `MobaSkill` 局内逻辑帧，零 Desync 风险；双真机跑通开战 -> 局内队内/全体聊天 -> 切后台重连追帧 -> 推爆水晶结算全流程零错误弹窗。

### 第 1 批（`Batch H1`）：`P0` 吞神童子封魔打断修复 + 纯内存态 TDR 数值/伤类精准热修（零引擎公式侵入）
- **施工内容**：
  1. **`#90 吞神童子` P0 修复**：`BuffDesc[190200]` 单次触发即移除 + `MobaSkill::PlaySkill @ IL_008C` `TriggerSkillCasting` 后眩晕/禁魔态中止施法守卫（守卫仅读取权威逻辑态 `attrib.GetState_Client(VERTIGO / DISABLE_ALL_SKILL)`，双端 100% 对称）；
  2. **高价值独立 TDR 数值热修**：`#40 功夫之神` 大招第 2/3 掌 `156% AD` 系数归位、`#98 小丑傀儡师` 大招改回法术结算、`#27 地精之神` 被动炸弹改法术结算、`#48 双子座星皇` `光耀` PVE/PVP 系数对齐、`#90/#91/#62`（及经确认的 `#28/#41`）物理技能 `iCriCoe=1` 禁意外暴击、`#41` `圣盾打击` 4 级伤害成长补齐、`#76` `音波拳` Lv4 `iUseMode=1`；
  3. **皮肤 Buff XML 缺失安全回退**：`ActorDisplayCtrl::GetReplaceSkinBuffActionPath` 文件不存在时回退原皮 `BuffDesc.szAction`（修复 `#39 风暴天使` `10392/10393` 大招强制转身）。
- **为什么最安全**：除 `PlaySkill @ IL_008C` 1 条极简权威状态守卫外，其余均为表加载完成后的确定性静态数值修正，各英雄完全隔离、互不耦合。

### 第 2 批（`Batch H2`）：白名单作用域 C# 技能节点补丁（强化普攻防白嫖 + 位移成长 + 瞬移朝向 + 透明防 `NaN`）
- **施工内容**：
  1. **强化普攻变体脱手即核销（严格白名单制）**：在 `SNAttack::LogicEnterDamage()` 末尾，**仅当 `skillId` 属于已核实的 `EN_ATTR_NORMAL_VARIANT` 一次性强化普攻变体白名单**（`#27: 1273000/01`、`#86`、`#88`、`#90: 1900105`、`#102` 及核实后的 `#50` 变体）时调用幂等 `this.LogicEnterQiaoYao()`——**100% 不触碰任何英雄的普通普攻 `attack01` 走 A**；
  2. **`#90 吞神童子` 1 技能位移成长与起手隐身**：`SetDirTransform::GetTargetPos` 对 `1900100..104` 动态读取 `skillData.iDist`（4.5m~6.0m），起飞即触发隐身/强化普攻挂载；
  3. **瞬移/闪避朝向修复**：在 `GetPositionRoleToward` / `TeleportNode` 支持 `rotToHit == true` 面向受击目标，一次性修复 `#54 灵狐公主`、`#33 暗影舞者`、`#69 圣剑女皇`、`#90 吞神童子`、`#97 刀锋少女`；
  4. **透明节点除零保护**：`Transparent::OnStart` 对 `timeLen <= 0` 短路防 `-Infinity / NaN`，并将 `#33` 与 `#90` 大招起手隐身时长对齐至 `1000`（0.10s）。

### 第 3 批（`Batch H3`）：`DoHurtEffect::CalcHitValue` 专属公式抗性/穿透/负甲保护修复
- **施工内容**：专门治理 `#33 暗影舞者`（`窒息之刃` 物穿生效与负甲防除零 + `涂毒` 走护甲）、`#35 狂暴泰坦`（`撕裂` 附伤走护甲）、`#37 众神之王`（`静电场` 走魔抗与魔免）、`#44 邪火神`（`灼热火焰` 走魔抗与魔免）。
- **为什么单独成批**：`DoHurtEffect::CalcHitValue` 是全游戏核心扣血热路径，必须按显式 `skillId` switch 分发（绝不改动其他使用真实伤害公式的英雄），全部采用引擎原有的 `Int64` 定点整数乘除法（**严禁引入 `float/double` 浮点运算**，杜绝 ARMv8 不同 CPU 微架构浮点舍入引发联机 Desync）。

### 第 4 批（`Batch H4`，可选打磨）：全服 22 位英雄死亡回放表头标签对齐 + `1914` 克隆模式目标变量按施法者隔离
- **施工内容**：
  1. 一次性导入 22 位英雄的表头 `MobaSkillData.damageType` 修正字典（仅改善死亡回放和伤害统计面板标签，零战斗结算变更）；
  2. （可选）在 `1914` 克隆大作战下为 `ModifyVarBuffEffectLocal` / `LayerAddbuff` 的目标变量（`#90 assassincoe`、`#33 aywzpoisonlayercnt`、`#71 jhtscoe`、`#88`、`#93 magecoe`）增加 `giver.battleActor.ActorId` 作用域隔离。

### 联机防 Desync 四条施工红线（贯穿 H1~H4 全程）
1. **绝对禁止在逻辑帧分支中使用本地视角变量**：任何技能/Buff/表热修代码**严禁**判断 `BattleUitls.IsPlayer(actor)`、`OwnerPlayerObjID`、本地帧率 `Time.deltaTime` 或 UI 状态；所有客户端对全部 10 个槽位英雄必须执行完全一致的内存表修正与 IL 分支。
2. **全程定点整数运算**：涉及伤害、护甲/魔抗折算、位移坐标（`Vector3D4` / `Int64`）的补丁必须 100% 使用 `int / long` 整数算术与引擎自带 `NormalizeD4()`，严禁混入 `float` 参与逻辑坐标或血量计算。
3. **皮肤回退双端对称**：`WemobaLanDetRandom` 皮肤黑名单（`10283 / 10391`）与 `GetReplaceSkinBuffActionPath` 回退必须在所有端静态无条件生效（基于统一的 APK 内置资源存在性，而非本地 `PlayerPrefs`），确保双端解析出完全相同的 `ResolvedSkinId` 与 `BuffFlow`（含 `<ActorFace>` 权威转向节点）。
4. **建议增加联机协议构建号校验（推荐在 `Batch S` 或 `Batch H1` 加入）**：由于技能表内存热修会改变权威战斗数值，新旧 APK 混排联机必然在第 1 次交火时产生血量分叉；建议在 `CREATE_ROOM_REQ` / `JOIN_ROOM_REQ` / `RECONNECT_REQ` 携带轻量 `patch_build_id`（或 `protocol_rev`），服务端确保同房间所有真人客户端处于同一战斗补丁版本，从根源上封死新旧包混连 Desync。
