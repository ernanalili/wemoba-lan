# 2026-12-25 线上联机日志审计与待改问题备忘录

> **交接说明**：本备忘录基于线上腾讯云联机服（`ubuntu@42.194.211.103`，容器 `wemoba-lan-server`）2026-12-25 实测日志与源码核对产出，**本会话未修改任何业务代码**，供下一对话直接按项修复并验证上线。

---

## 1. 线上运行概况与今日对局统计

- **服务端状态（14:19:58 CST 采样）**：`wemoba-lan-server` 运行 `44m (healthy)`，`min_client_build=12`，`create_secret_enabled=true`，内存 RSS `80.21 MB` / Heap `12.62 MB`，`active_rooms=0`，`connected_clients=1`（存在 1 条退房后未关闭的空挂连接）。
- **日志窗口限制**：容器于 **2026-12-25 13:35:42 CST** 重建重启（发 v12 新容器），旧容器 stdout 已被 Docker 清理；本次审计覆盖 **13:35:42 ~ 14:19:58 CST（共 408 行）**。另核查 `/home/ubuntu/wemoba-lan/replays/desync/`，今日 **0 个新 desync 回放落盘**（仅有 12-24 22:02 旧文件）。
- **总体数据**：
  - 独立 IP：**14 个**；独立玩家 ID：**11 个**（其中 8 个为默认昵称 `离线玩家`，3 个自定义：`猪腿`、`三风`、`名字是七个字的`）。
  - 建房总数：**13 个**（12 个在 `LOBBY` 阶段解散未开局，**实际开打并打完 1 局**）。
  - 严重错误 / 分叉：**`0 ERROR`、`0 Desync`**。
- **已开打对局详情（房间 `303793`，`m_1798178213942_303793_fba74a5e`）**：
  - **模式与阵容**：`5v5` 无限火力（`mapId=1913`，4 真人 + 6 AI）；蓝方 `猪腿`（双子座星皇 `h48/sk10481`）、`p_a221bc52`（斗战神 `h38/sk10382`）；红方 `p_a6354a62`（机械姬 `h64/sk1064`）、`名字是七个字的`（小丑傀儡师 `h98/sk1098`）。
  - **时长与同步**：`13:56:53` 开始加载 → `13:57:20` 开战（加载 `26.2s`，4/4 全部正常完成）→ `14:12:01` 结算，共 **13,361 帧（14 分 42 秒 / 881.8s）**，**88/88 次 `frame_state_hash_ok` 全绿零分叉**，v12 已彻底解决此前 ~1105 帧 `TeleportNode` 闪退。
  - **局内断连与重连**：
    - `14:06:24`（`frame=8254`）：`猪腿` `ECONNRESET` 掉线，`13.8s` 后成功重连并补帧 `211` 帧（`4,760 B`），后续继续同步零分叉；
    - `14:09:20`（`frame=10902`）：`名字是七个字的` 弱网补拉 `9` 帧（`796 B`）成功；
    - `14:10:41`（`frame=12143`）与 `14:10:54`（`frame=12334`）：`p_a6354a62` 与 `猪腿` 在 12.5 秒内先后 `ECONNRESET` 未重连；约 1 分钟后其余 2 名在线真人以 `SURRENDER`（红方胜）结束本局。

---

## 2. 待修复问题清单（含源码定位与最小方案）

### P1-1：客户端退房及终态拒绝后未主动关闭 TCP，产生僵尸连接

- **线上铁证**：
  - `14:01:02`（`183.166.57.14`）：加房遇 `MATCH_ALREADY_STARTED` + 兜底重连报 `PLAYER_NOT_FOUND` 后未关 Socket，空挂 **120s** 被 `tcp_evicted_unauthenticated` 强踢；
  - `14:03:26`（`121.9.189.223`）：重连已过期房 `321606` 报 `ROOM_NOT_FOUND` 后未关 Socket，空挂 **120s** 被 `tcp_evicted_unauthenticated` 强踢；
  - `14:13:39`（`121.22.29.122` / `p_a221bc52`）：对局 `303793` `explicit_leave` 退房后未关 Socket 且停发心跳，空挂 **75s** 被 `player_evicted_heartbeat` 强踢；
  - `14:19:58` 采样时 `active_rooms=0` 但 `connected_clients=1`（`p_1812ee34` `14:12:01` 退房后已空挂近 8 分钟仍在发心跳）。
- **源码根因**：
  1. `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:799-809`：`RequestLeaveRoom()` 发送 `LEAVE_ROOM_REQ` 后只调用 `ResetOnlineState("LEFT ROOM")`，未在发出后关闭底层 Socket。
  2. `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:1357-1375`：`ResetOnlineState()` 仅在 `if (Socket.IsConnecting)` 时调用 `Socket.Disconnect()`，对已连接态（`Socket.IsConnected == true`）直接放行不管。
  3. `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:1960-1988`：处理 `RECONNECT_REQ` 失败返回 `ROOM_NOT_FOUND` / `PLAYER_NOT_FOUND`（包括 `MATCH_ALREADY_STARTED` 自动兜底重连失败分支）时未调用 `Socket.Disconnect()`；同理 `JOIN_ROOM_REQ` 返回 `ROOM_NOT_FOUND` 等终态错误且当前不在任何房间时也未关闭连接。
- **最小修复方案**：
  - 配合 **P1-4** 改进 `MATCH_ALREADY_STARTED -> RECONNECT_REQ` 的触发条件，仅对确属该局的掉线玩家保留自动回局兜底。
  - 在 `RECONNECT_REQ` 返回 `ROOM_NOT_FOUND` / `PLAYER_NOT_FOUND`（且不处于局内/房间内）以及 `JOIN_ROOM_REQ` 被终态拒绝（如 `ROOM_NOT_FOUND`、`MATCH_ALREADY_STARTED` 且不可重连）且 `!IsOnlineRoom && !IsOnlineGame` 时，立即调用 `Socket.Disconnect()`。
  - 在 `RequestLeaveRoom()` 发送 `LEAVE_ROOM_REQ` 后增加轻量延迟断开（或在收到/发送完 `LEAVE_ROOM_REQ` 冲刷缓冲后 `Socket.Disconnect()`，避免刚 `SendJson` 就同步 RST 导致服务端收不到 `LEAVE_ROOM_REQ`）；同时审查 `ResetOnlineState` 在 `!keepPendingEnd && !IsOnlineRoom && !IsOnlineGame` 路径上的断连时机，确保回到游戏大厅后无残留 TCP 连接。
- **影响面**：客户端热更 DLL 可覆盖（`WemobaLanRuntime.dll`）。

---

### P1-2：服务端日志仅靠 Docker `json-file`，发版重建容器丢失当日全部记录

- **线上铁证**：今日 `13:35:42` 发 v12 重建容器后，13:35 之前全天对局与异常日志全部丢失，无法复盘全天打了多少局及早间问题。
- **源码根因**：
  - `wemoba-lan/server/src/logger.ts:68-97`：仅写 `process.stdout` / `process.stderr`。
  - `wemoba-lan/server/docker-compose.yml:8,14-16,44-48`：容器启用了 `read_only: true`，仅挂载 `./replays:/app/replays` 与 `./config:/app/config:ro`，未挂载持久化日志目录。
- **最小修复方案**：
  1. 在 `wemoba-lan/server/docker-compose.yml` 挂载可写卷 `./logs:/app/logs` 并增加环境变量 `LOG_DIR: "${LOG_DIR:-/app/logs}"`（可选 `LOG_RETENTION_DAYS: "${LOG_RETENTION_DAYS:-14}"`）。
  2. 在 `wemoba-lan/server/src/logger.ts` 中新增可选按日追加写文件（`server-YYYY-MM-DD.log`，按 CST 或 UTC 日期切分，失败时静默降级回仅 stdout 绝不影响主流程），并支持启动/每日自动清理超期旧日志。
  3. 可选：在 `room_manager.ts` 的 `match_ended` 处同步追加一行紧凑 JSONL 到 `matches-YYYY-MM-DD.jsonl`（记录 `matchId / roomCode / mode / mapId / humans / durationSec / finalFrame / desync / endReason`），方便随时一行命令统计全天局数。
- **影响面**：纯服务端改动，无需客户端发包。

---

### P1-3：开房口令首次空字段探测 `hasSecretField=false` 刷屏 `WARN` 并误计入爆破限流

- **线上铁证**：44 分钟内产生 **18 次 `INVALID_CREATE_SECRET` WARN**（涉及 9 个 IP），其中 **14 次 `hasSecretField=false`**（每个首次建房的新玩家必定先触发 1 次），仅 4 次是真正填错口令（`hasSecretField=true`）。
- **源码根因**：
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:660-666` 与 `:1861-1870`：客户端在本地未缓存口令时，会先发一次不带 `create_secret` 的 `CREATE_ROOM_REQ` 探测服务端是否开启口令，被服务端拒回 `INVALID_CREATE_SECRET` 后才弹窗 `OpenCreateSecretDialog(hadSaved)`。
  - 服务端未区分“无口令探测 (`hasSecretField=false`)”与“携带错误口令 (`hasSecretField=true`)”，统一记为 `WARN` 并累加 `authFailCount`（接近 `authFailLimit=10` 时同出口 IP/局域网玩家可能被误限流）。
- **最小修复方案**：
  - **服务端（推荐先改）**：在 `wemoba-lan/server/src/room_manager.ts` 校验 `CREATE_ROOM_REQ` 口令处：
    - 当 `hasSecretField === false`（客户端探测未带口令）时，仍返回 `INVALID_CREATE_SECRET` 以触发客户端弹窗，但日志降级为 `INFO`（如 `create_secret_prompted`），且**不计入** `authFailCount` 暴力破解限流；
    - 当 `hasSecretField === true` 且口令不匹配时，维持 `WARN` 与 `authFailCount` 限流不变。
  - **客户端（可选体验优化）**：若确定长期开启口令，也可在建房入口检测到 `CreateRoomSecret` 为空时直接弹出输入提示或给出明显文案引导（如“首次建房需输入口令”），减少一次无意义的 TCP 建连-拒绝-断连往返。

---

### P1-4：进已开打房间盲发多余 `RECONNECT_REQ`（未区分局内掉线玩家与路人误进）

- **线上铁证**：
  - `13:59:02`（`183.166.57.14` / `p_06014e41`）、`13:59:40` 与 `13:59:41`（`45.116.153.148` / `p_18f2014c`）共 **3 次**：非本局玩家输入已开打的房号 `303793`，收到 `JOIN_ROOM_REQ -> MATCH_ALREADY_STARTED` 后，客户端均立刻自动补发 `RECONNECT_REQ` 并必然被拒 `PLAYER_NOT_FOUND`，同时给玩家误导性弹出“对局进行中，正在尝试重连回原战局...”提示，再闪切“您不在该对局中”。
- **源码根因**：
  1. `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:1934-1951`：收到 `JOIN_ROOM_REQ` 的 `MATCH_ALREADY_STARTED` 后，客户端未校验自己是否曾属于该房间（`PlayerPrefs` 中也未持久化上次有效对局房号），直接无条件补发 `RECONNECT_REQ`。
  2. `wemoba-lan/server/src/room_manager.ts:1550-1560`：服务端在 `room.state !== 'LOBBY'` 返回 `MATCH_ALREADY_STARTED` 时，未顺手用 `this.findHumanById(room, req.player_id.trim())` 告知客户端该 `player_id` 是否可重连回此局。
- **最小修复方案**：
  - **推荐（前后端协同，兼顾杀进程重开输房号回局）**：
    1. **服务端**（`wemoba-lan/server/src/room_manager.ts:1550-1560`）：返回 `MATCH_ALREADY_STARTED` 的 `ERROR_RESP` 载荷中附带布尔字段 `can_reconnect`（判定 `Boolean(reqPlayerId && this.findHumanById(room, reqPlayerId))`；或仅当 `can_reconnect === true` 时返回独立错误码如 `MATCH_ALREADY_STARTED_RECONNECTABLE`，向下兼容旧版客户端）。
    2. **客户端**（`wemoba-lan/client-patch/runtime/WemobaLanSession.cs:1934-1951`）：
       - 若响应带 `can_reconnect`（明确为 `false`），直接 Toast「该房间对局已开始，无法加入」并按 **P1-1** 立即 `Socket.Disconnect()`，**不再盲发 `RECONNECT_REQ`**；
       - 仅当 `can_reconnect == true`（或兼容旧服务端无该字段时，校验本地 `PlayerPrefs` 记录的 `wemoba_lan_last_room_code == _lastJoinAttemptRoomCode`）才自动发 `RECONNECT_REQ` 执行掉线回局兜底。
  - **影响面**：服务端 + 客户端热更 DLL 联动（向下兼容老客户端，老客户端仍按原逻辑兜底不报错）。

---

### P2-1：选人阶段 `skinId=0` 初值异常与 `hero_select_stage` 上报滞后

- **线上铁证**：
  - 房间 `303793` 中 `p_a6354a62` 在 `13:56:11.882` 进入选人阶段时上报 `heroId=64 skinId=0`（之后在 `13:56:26` 手动重新点选后才变为 `skinId=1064`）。
  - 房间 `303793` 中其余 3 人在 `13:56:11` 同步进入选人阶段，而 `p_a221bc52` 延迟了 **29 秒**（`13:56:40`）才上报 `hero_select_stage`。
- **源码定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:850-873`（`RequestSelectHero` 直接透传调用方传入的 `skinId`，当 `heroId > 0 && skinId <= 0` 时未兜底回填该英雄默认皮肤 `1000 + heroId` 或合法默认皮）。
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs` 中收到房主切入选人阶段通知后的 UI 切换与 `RequestSelectHero(..., phaseSignal: 1)` 触发逻辑。
- **最小修复方案**：
  - 在客户端 `RequestSelectHero`（以及服务端接收 `SELECT_HERO_REQ` 时）对 `heroId > 0 && skinId <= 0` 做兜底归一化为该英雄合法默认皮肤，防止同步到其他客户端时出现皮肤 ID 为 0 的异常模型/头像。
  - 检查 `WemobaLanNativeRoomUI.cs` 中成员端监听选人阶段信号切换 UI 的轮询/回调时机，确认是否存在偶发未立即自动跳转选人页的问题。

---

### P2-2（待观察/核实）：低延迟玩家高频 `ECONNRESET`（10 次）

- **线上现象**：
  - 选人房 `939352`（持续 `580s` 最终流局）：`猪腿`（RTT `46~57ms`）与 `p_a6354a62`（RTT `22~23ms`）各出现 **2 次 `read ECONNRESET`**，因大厅断线宽限期 `graceMs=20000`（20s）偏短，反复触发被踢 + 房主转移，拖垮整房节奏。
  - 战斗房 `303793`：`猪腿` 在 `frame=8254`（9m）`ECONNRESET`（重连成功），随后在 `frame=12143`（13.5m）`p_a6354a62`（RTT `10ms`）与 `frame=12334` `猪腿`（RTT `40ms`）在 **12.5 秒内先后 `ECONNRESET`** 且未再重连。
- **排查与改进建议**：
  1. **先向玩家（`猪腿` 等）确认**：`939352` 选人期间和 `303793` 打到 13 分半时，是**切后台/微信/锁屏**被系统断网，还是发生了**客户端闪退**？
  2. **若为切后台导致大厅反复被踢**：可考虑将服务端大厅断线宽限期从 `20s` 适度放宽至 `45s~60s`（房主已有手动踢掉线玩家按钮 `RequestKickPlayer`，不会卡死房间），减少选人阶段切微信发房号回来就被踢的挫败感。
  3. **若为偶发闪退**：建议在客户端重连或下次建房握手时附带上一次本地崩溃/异常退出摘要（或核对 `303793` 13.5 分钟附近是否涉及特定英雄技能/后期事件），便于服务端日志直接区分“切后台断网”与“闪退”。

---

## 3. 推荐实施顺序（给下一对话的施工指引）

1. **服务端快修（可直接独立上线，零客户端风险）**：
   - 落地 **P1-2**（`docker-compose.yml` 挂 `./logs:/app/logs` + `logger.ts` 按日落盘 + 可选 `matches-YYYY-MM-DD.jsonl`）；
   - 落地 **P1-3 服务端部分**（区分 `hasSecretField=false` 为 `INFO` 且不计爆破次数）；
   - 落地 **P1-4 服务端部分**（`room_manager.ts:1550-1560` 在 `MATCH_ALREADY_STARTED` 响应中附带 `can_reconnect` 判定）；
   - 按需将大厅断线宽限期 `LOBBY_DISCONNECT_GRACE_MS` 从 `20s` 调整到 `45s`（**P2-2**）。
   - 验证：`npm run typecheck && npm run build` 零错，rsync 到 `/home/ubuntu/wemoba-lan/` 重建容器并核验 `/healthz` 与 `/home/ubuntu/wemoba-lan/logs/` 正常写入。
2. **客户端热更修复（合入下一版热更 DLL）**：
   - 落地 **P1-1**（退房与终态拒绝关闭 Socket，消灭僵尸连接）；
   - 落地 **P1-4 客户端部分**（仅在 `can_reconnect == true` 或本地记录曾属该房时才发 `RECONNECT_REQ`，避免路人误进盲发重连与误导性 Toast）；
   - 落地 **P2-1**（`heroId > 0 && skinId <= 0` 默认皮肤归一化 + 检查成员端进选人阶段同步延迟）；
   - 按 `wemoba-lan/tools/publish-hotfix.sh` 流程过门禁验证。
