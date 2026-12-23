# 《全民超神》异地开黑联机服务端通信协议规范（PROTOCOL v1.1 — 对齐游戏真实数据）

本文档定义 `wemoba-lan/server` 与客户端补丁层（Mono.Cecil 字节码注入 `WemobaLanSocket` / `WemobaLanSession` / `WemobaLanLockstepDriver`）之间的唯一权威通信协议。

## 1. 传输层与端口约定

| 服务 | 默认监听地址 | 容器宿主机映射（`docker-compose.yml`） | 环境变量 | 说明 |
| --- | --- | --- | --- | --- |
| 主联机 TCP | `0.0.0.0:19100` | `0.0.0.0:19100:19100` | `TCP_ADDR` | 长连接，启用 `TCP_NODELAY` 与 `SO_KEEPALIVE` |
| 运维只读 HTTP | `0.0.0.0:19101` | `127.0.0.1:19101:19101`（仅宿主机本机回环访问） | `HTTP_ADDR` | 仅提供只读 `GET /healthz` 与 `GET /rooms`，不对公网暴露 |

安全红线：服务端配置层强制禁止监听宿主机 `80` 与 `443` 端口；`CREATE_ROOM_SECRET` 仅通过运行时环境变量注入，严禁在源码或镜像中硬编码或写入日志。

## 2. TCP 外层统一分帧格式（Length-Prefixed Binary Frame）

所有客户端与服务端双向消息均采用统一的 **4 字节大端长度头 + 1 字节消息类型 + 变长载荷**：

```text
+-----------------------+------------------+-----------------------------+
|  Length N (4 Bytes)   | MsgType (1 Byte) |   Payload (N - 1 Bytes)     |
|     uint32 Big-Endian |      uint8       |   UTF-8 JSON 或 原始二进制   |
+-----------------------+------------------+-----------------------------+
```

- **`N`（`uint32 BE`）**：后续字节总数，即 `N = 1 + Payload.byteLength`。
- **合法范围**：`1 <= N <= 1048576`（单包硬上限 **1 MB**）。收到 `N < 1` 或 `N > 1048576` 时服务端立即断开连接。
- **字节序约定**：
  - 外层分帧头与 `0x30 ~ 0x33` 帧容器头统一使用 **网络字节序（Big-Endian，大端）**；
  - 帧容器内部透传的单条 `Moba.comm_sync_struct`（40 字节 = `10 × int32`）保持游戏引擎原生 **Little-Endian（小端）**，客户端 `BattleInput.EnCode` / `CreateBySyncData` 零转换直通！

## 3. 消息类型总表（`MsgType`）

| 十六进制 | 十进制 | 常量名 | 方向 | 载荷编码 | 用途 |
| --- | --- | --- | --- | --- | --- |
| `0x01` | 1 | `MSG_PING` | C -> S | JSON | 客户端心跳探测与上次 RTT 上报 |
| `0x02` | 2 | `MSG_PONG` | S -> C | JSON | 服务端心跳回包（原样回传 `client_ts` 与 `server_ts`） |
| `0x0F` | 15 | `MSG_ERROR` | S -> C | JSON | 请求错误应答（含 `code`、`message`、`req_msg_type`） |
| `0x10` | 16 | `MSG_CREATE_ROOM_REQ` | C -> S | JSON | 创建房间（`1v1` / `3v3` / `5v5`，可选携带英雄/皮肤/宝石/地图） |
| `0x11` | 17 | `MSG_CREATE_ROOM_RESP` | S -> C | JSON | 建房成功，返回 6 位数字 `room_code`、`player_id`、`slot` 与 `player_num_id` |
| `0x12` | 18 | `MSG_JOIN_ROOM_REQ` | C -> S | JSON | 按 6 位数字 `room_code` 加入房间 |
| `0x13` | 19 | `MSG_JOIN_ROOM_RESP` | S -> C | JSON | 加房成功，返回自动均衡分配的阵营、`slot` 与 `player_num_id` |
| `0x14` | 20 | `MSG_LEAVE_ROOM_REQ` | C -> S | JSON | 主动离开当前房间 |
| `0x15` | 21 | `MSG_LEAVE_ROOM_RESP` | S -> C | JSON | 离房确认 |
| `0x16` | 22 | `MSG_SWITCH_TEAM_REQ` | C -> S | JSON | 切换阵营（蓝方 `1` / 红方 `2`）或指定空闲槽位 |
| `0x18` | 24 | `MSG_SELECT_HERO_REQ` | C -> S | JSON | 更新英雄 `hero_id`、皮肤 `skin_id`、双召唤师技能、6 槽宝石 `stone_ids`、昵称与准备态 |
| `0x19` | 25 | `MSG_ROOM_CHAT_REQ` | C -> S | JSON | 房间/加载/局内聊天与快捷短语请求（`scope`: `'room' \| 'battle_team' \| 'battle_all'`，可选 `quick_id`、`hero_id`） |
| `0x1A` | 26 | `MSG_ROOM_STATE` | S -> C | JSON | 房间全量状态快照广播 |
| `0x1B` | 27 | `MSG_ROOM_CHAT_BROADCAST` | S -> C | JSON | 聊天与快捷短语广播（`battle_team` 严格仅向同阵营在线真人 Socket 物理隔离下发） |
| `0x20` | 32 | `MSG_START_MATCH_REQ` | C -> S | JSON | 房主触发开局（未满槽位从 V55 真实 56 英雄池不重复补位并抽取合法非原皮 `skin_id`） |
| `0x21` | 33 | `MSG_MATCH_INIT` | S -> C | JSON | 开局权威初始化广播（含 `map_id`、`mainland_play_type`、`random_seed`、全员 `roster`） |
| `0x22` | 34 | `MSG_BATTLE_LOADED` | C -> S | JSON | 客户端地图与实体加载 100% 完成屏障上报 |
| `0x23` | 35 | `MSG_BATTLE_START` | S -> C | JSON | 全员加载完成（或 40s 超时保护触发），启动第 1 帧锁步循环 |
| `0x24` | 36 | `MSG_RECONNECT_REQ` | C -> S | JSON | 断线重连绑定（携带 `room_code` + `player_id`） |
| `0x25` | 37 | `MSG_RECONNECT_RESP` | S -> C | JSON | 重连确认（含当前 `current_frame`、`match_init` 与房间状态） |
| `0x26` | 38 | `MSG_END_MATCH_REQ` | C -> S | JSON | 对局结算上报 |
| `0x27` | 39 | `MSG_MATCH_ENDED` | S -> C | JSON | 对局结束广播（清理临时人机并将房间重置回 `LOBBY` 大厅态） |
| `0x30` | 48 | `MSG_FRAME_INPUT` | C -> S | **Binary** | 局内单条玩家操作输入（不透明 `[]byte` 原样透传） |
| `0x31` | 49 | `MSG_FRAME_BROADCAST` | S -> C | **Binary** | 固定 Tick 锁步聚合帧广播（含服务端断线托管自动注入的 40B 指令） |
| `0x32` | 50 | `MSG_REPLAY_REQ` | C -> S | **Binary** | 断线追帧请求 `[from_frame, to_frame]` |
| `0x33` | 51 | `MSG_REPLAY_RESP` | S -> C | **Binary** | 断线追帧批量响应（内嵌与实时广播逐字节一致的帧记录） |

## 4. 模式、地图、`MainlandPlayType` 与槽位 `player_num_id` 权威映射

经对 V55 `Assembly-CSharp.dll`（`PVPSystemCtrl::PVE1Fuc / PVE3Fuc / PVE5Fuc / PVPMobaFuc`）与 `MapDesc.tdr` 实测核验，各模式默认参数如下：

| 模式 (`mode`) | 蓝方槽位 (`team=1`) | 红方槽位 (`team=2`) | `player_num_id` (`Moba.BattlePlayer.PlayerId`) | 默认 `map_id` (`MapDesc.iID`) | 默认 `mainland_play_type` (`MainlandPlayType`) |
| --- | --- | --- | --- | --- | --- |
| `"1v1"` | `slot 0` | `slot 1` | `slot + 1`（`1..2`） | `1`（PVP正式） | `5`（`EN_MAINLAND_PLAY_TYPE_PVP_1V1_PVC`） |
| `"3v3"` | `slot 0..2` | `slot 3..5` | `slot + 1`（`1..6`） | `1`（PVP正式） | `3`（`EN_MAINLAND_PLAY_TYPE_PVE_HD` / 协议约定 `3`） |
| `"5v5"` | `slot 0..4` | `slot 5..9` | `slot + 1`（`1..10`） | `1901`（PVP正式；可传 `1902` 切 MOBA大地图） | `9`（`EN_MAINLAND_PLAY_TYPE_PVP_MOBA_5V5`） |

- **`player_num_id`**：恒等于 `slot + 1`（范围 `1..10`），客户端在 `WemobaLanLockstepDriver::Start()` 中直接用 `player_num_id` 作为 `BattlePlayerManager.CreatePlayer(player_num_id, nickname)` 的整数 `PlayerId`。

## 5. 控制阶段核心 JSON 字段规范

### 5.1 房间玩家槽位结构（`RoomSnapshot.players[]` 与 `MatchInitPayload.roster[]` 对齐字段）

| 字段名 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `slot` | `number` | `0..9` | 0 基槽位索引（前 `team_size` 个为蓝方 `team=1`，后 `team_size` 个为红方 `team=2`） |
| `player_num_id` | `number` | `slot + 1` | 权威整数玩家 ID（`1..10`），直接对应客户端 `Moba.BattlePlayer.PlayerId` |
| `team` | `1 \| 2` | `1` / `2` | `1` = 蓝方（`BlueTeam`），`2` = 红方（`RedTeam`） |
| `player_id` | `string` | 自动或客户端传入 | 会话绑定与断线重连字符串标识（人机为 `"ai_slot_<slot>"`） |
| `nickname` | `string` | `"Player-xxxx"` | 玩家或人机显示昵称 |
| `is_ai` | `boolean` | `false` | `false` = 真人玩家，`true` = 服务端确定性补位人机 |
| `hero_id` | `number` | `0`（大厅未选） | 真实英雄 ID（如 `22` 极光女神、`23` 玉面剑魔、`56` 堕落天使） |
| `skin_id` | `number` | `0`（原皮） | 英雄皮肤 ID（真人保留原值 `0` 或所选皮肤；人机从 V55 真实合法非原皮池确定性抽取，如 `10221`、`10231`、`10561`） |
| `summoner_skill_id` | `number` | `1` | 第 1 个召唤师技能 ID |
| `summoner_skill_2` | `number` | `0` | 第 2 个召唤师技能 ID（向后兼容可选字段） |
| `stone_ids` | `number[6]` | `[0,0,0,0,0,0]` | 长度固定归一化为 6 个非负整数的英雄宝石槽配置 ID（`MOBAProtocol.StoneScheme`） |

### 5.2 建房 `0x10` / 选人 `0x18` 请求示例（全部新增字段向后兼容可选）

```json
// 0x10 MSG_CREATE_ROOM_REQ (C -> S)
{
  "mode": "5v5",
  "create_secret": "optional-passcode-when-enabled",
  "nickname": "PlayerA",
  "player_id": "p_alice_01",
  "map_id": 1901,
  "hero_id": 23,
  "skin_id": 10232,
  "summoner_skill_id": 1,
  "summoner_skill_2": 4,
  "stone_ids": [30101, 30201, 30301, 30401, 30501, 30601]
}

// 0x18 MSG_SELECT_HERO_REQ (C -> S) 支持任意子集增量更新
{
  "hero_id": 56,
  "skin_id": 10561,
  "summoner_skill_id": 1,
  "summoner_skill_2": 5,
  "stone_ids": [30105, 30205, 30305, 30405, 30505, 30605],
  "ready": true
}
```
注：客户端传入的 `stone_ids` 无论长短都会被服务端安全归一化为长度固定为 `6` 的非负整数数组（缺省补 `0`，超长截断至 6 项）；未传时保留该玩家当前已设置的 `stone_ids`（初始为 `[0,0,0,0,0,0]`）。

#### 开房口令与防暴破限流规则（好友加房零门槛）

- **`CREATE_ROOM_REQ.create_secret`（可选 `string`）**：
  - 当服务端环境变量 `CREATE_ROOM_SECRET` 为空（默认 `""`）时，不校验口令；
  - 当 `CREATE_ROOM_SECRET` 非空时，仅 `0x10 MSG_CREATE_ROOM_REQ` 校验 `create_secret`（`trim()` 后常量时间比对 `crypto.timingSafeEqual`）。若缺失或不匹配，服务端通过 `0x0F MSG_ERROR` 返回 `{ "code": "INVALID_CREATE_SECRET", "message": "需要正确的开房口令", "req_msg_type": 16 }`，**保持当前 TCP 长连接不断开**，方便客户端原地重输；
  - **`0x12 MSG_JOIN_ROOM_REQ` 绝不校验口令**：受邀好友只需输入 6 位数字 `room_code` 即可零门槛加入房间。
- **连接与鉴权防刷限流错误码（`0x0F MSG_ERROR`）**：
  - `INVALID_CREATE_SECRET`：创建房间口令缺失或错误（`"需要正确的开房口令"`）。
  - `RATE_LIMITED`：
    1. 同一客户端 IP 在滑动窗口 `AUTH_FAIL_WINDOW_MS`（默认 `60000` ms）内累计出现 `CREATE_ROOM` 口令错误或 `JOIN_ROOM` 房间号不存在（`ROOM_NOT_FOUND`）达 `AUTH_FAIL_LIMIT`（默认 `10` 次）后，后续建房/加房请求将被拒绝并返回 `{ "code": "RATE_LIMITED", "message": "操作过于频繁，请 1 分钟后再试" }`；
    2. 同一客户端 IP 并发活跃 TCP 连接数达到 `MAX_CONNS_PER_IP`（默认 `10`，满足同 WiFi 多手机开黑）后，超出连接返回 `RATE_LIMITED` 并立即断开超出连接；
    3. 局内单玩家单帧指令条数超过 `MAX_CMDS_PER_PLAYER_PER_TICK`（默认 `64`）。
  - `SERVER_FULL`：当前活跃房间总数达到 `MAX_ROOMS`（默认 `30`）。

### 5.3 开局权威初始化广播 `0x21 MSG_MATCH_INIT`

```json
{
  "room_code": "839204",
  "match_id": "m_1766385600000_839204_9f12a3b4",
  "mode": "5v5",
  "map_id": 1901,
  "mainland_play_type": 9,
  "random_seed": 20261222,
  "tick_ms": 66,
  "load_timeout_ms": 40000,
  "roster": [
    {
      "slot": 0,
      "player_num_id": 1,
      "team": 1,
      "player_id": "p_alice_01",
      "nickname": "PlayerA",
      "is_ai": false,
      "ai_difficulty": 0,
      "hero_id": 56,
      "skin_id": 10561,
      "summoner_skill_id": 1,
      "summoner_skill_2": 5,
      "stone_ids": [30105, 30205, 30305, 30405, 30505, 30605]
    },
    {
      "slot": 1,
      "player_num_id": 2,
      "team": 1,
      "player_id": "ai_slot_1",
      "nickname": "超神人机2号",
      "is_ai": true,
      "ai_difficulty": 2,
      "hero_id": 41,
      "skin_id": 10412,
      "summoner_skill_id": 2,
      "summoner_skill_2": 0,
      "stone_ids": [0, 0, 0, 0, 0, 0]
    }
    /* ... 严格按 slot 0 .. max_players-1 升序排列的全部槽位 ... */
  ]
}
```
- **真实人机英雄与皮肤池保证**：`src/hero_roster.ts` 内置从 V55 APK 四重交叉核验（`HeroDesc` ∩ `HeroSkinDesc` ∩ `HeroCache::HasRosterPortrait` ∩ `assets/Res/H_R_<hero>_<skin>.bytes`）提取的 **56 位真实可玩英雄及其合法非原皮 `skin_id` 列表**。人机补位优先保证**全场 10 人英雄互不重复**，并用 `mulberry32(random_seed)` 确定性抽取合法非原皮 `skin_id`；真人已选的 `hero_id`、`skin_id`、`stone_ids` 100% 原样保留下发。

### 5.4 房间与局内聊天 / 快捷短语 `0x19 MSG_ROOM_CHAT_REQ` & `0x1B MSG_ROOM_CHAT_BROADCAST`

聊天与局内快捷短语全程复用独立 JSON 控制包（**绝不进入 `0x30/0x31` 帧同步二进制流，0% Desync 风险**），在 `LOBBY`、`LOADING`、`IN_BATTLE` 全阶段均可用：

```json
// 0x19 MSG_ROOM_CHAT_REQ (C -> S)
{
  "text": "集合准备团战",
  "scope": "battle_team",
  "quick_id": 200,
  "hero_id": 22
}

// 0x1B MSG_ROOM_CHAT_BROADCAST (S -> C)
{
  "room_code": "839204",
  "sender_id": "p_alice_01",
  "sender_name": "PlayerA",
  "slot": 0,
  "team": 1,
  "text": "集合准备团战",
  "server_ts": 1766460000000,
  "scope": "battle_team",
  "quick_id": 200,
  "hero_id": 22
}
```

- **向后兼容与字段校验**：`scope` 缺省或非法值自动归一化为 `'room'`；`quick_id`（`1..9999`）与 `hero_id`（`1..9999`，缺省回退至服务端记录的 `player.heroId`）仅在 `> 0` 时随广播下发。
- **阵营物理隔离**：当 `scope === 'battle_team'` 时，服务端严格仅向 `p.team === player.team` 的同阵营在线真人 Socket 发送 `0x1B`，敌方阵营 TCP 收包数为 `0`；`scope === 'battle_all'` 或 `'room'` 时向房间全体在线真人广播。
- **长度与频控保护**：单条 `text` 清洗控制字符与孤立代理项后截断至 `<= 120` 字符且 `<= 360` UTF-8 字节（空消息返回 `EMPTY_CHAT`）；单连接滑动窗口 `5 条 / 5000ms`（超限返回 `CHAT_RATE_LIMITED`）；服务端日志仅记录元数据，严禁输出聊天明文。

## 6. 局内帧同步二进制载荷规范与断线自动托管扩展（`0x30 ~ 0x33`）

### 6.1 `0x30 MSG_FRAME_INPUT`（客户端 -> 服务端）
```text
Offset  Size     Type        Field               Description
0       4        uint32 BE   client_frame_hint   客户端本地参考帧号
4       M        bytes       raw_cmd_bytes       不透明单条操作命令原始字节（0 <= M <= 65535，通常为 40B comm_sync_struct）
```
服务端对客户端发来的 `raw_cmd_bytes` **不做任何修改或过滤，100% 原样透传**。

### 6.2 `0x31 MSG_FRAME_BROADCAST`（服务端 -> 房间全员广播）
```text
Offset  Size     Type        Field               Description
0       4        uint32 BE   frame_no            权威服务端帧号（1, 2, 3, ...，每 TICK_MS 递增 1）
4       2        uint16 BE   cmd_count           本帧包含的操作命令总条数（无输入空帧时为 0，总长仅 6 字节）
--- 以下结构重复 cmd_count 次（按 player_slot 升序排列） ---
+0      1        uint8       player_slot         触发该命令的玩家 0 基槽位号（0 .. 9）
+1      2        uint16 BE   cmd_len             该条命令的字节长度（如 comm_sync_struct 为 40）
+3      cmd_len  bytes       raw_cmd_bytes       客户端原样命令字节 或 服务端自动注入的 40B 托管指令
```

### 6.3 服务端断线自动托管与重连恢复帧指令（40 字节 Little-Endian `Moba.comm_sync_struct`）

在 `IN_BATTLE` 局内阶段，为保证某位真人掉线后全房间所有客户端在同一权威逻辑帧将该英雄切换为确定性本地行为树 AI（`BattleActor::EnableAutoAI(true)`），并在其重连后同步交回手控：

1. **触发时机**：
   - **断线开启托管（`t1 = 1`）**：当某个真人玩家连接断开且超过宽限期 `AUTO_AI_GRACE_MS`（默认 **`2000ms`**，环境变量可调）仍未重连时，服务端在下一个锁步 Tick（设帧号为 `F`）自动向该玩家的 `player_slot` 注入一条 40 字节 `CMD_EXT_SET_AUTO_AI` 指令，随 `0x31 MSG_FRAME_BROADCAST` 广播给所有在线玩家，并**同步写入 `frameHistory`**（确保掉线者后续补帧时也能在同一帧执行 `EnableAutoAI(true)`，彻底杜绝追帧失步！）。
   - **重连恢复手控（`t1 = 0`）**：当已被托管的真人玩家通过 `0x24 MSG_RECONNECT_REQ`（或携带原 `player_id` 的 `0x12 MSG_JOIN_ROOM_REQ`）恢复在线后，服务端在紧接着的下一个锁步 Tick（设帧号为 `F'`）自动在该玩家槽位最前端注入一条 `t1 = 0` 的 40 字节指令，全员同步执行 `EnableAutoAI(false)` 交回玩家手控。
2. **40 字节二进制精确布局（`10 × int32 Little-Endian`）**：

```text
Offset  Size  Type       Field       Value / Description
0       4     int32 LE   cmd_id      21 (CMD_EXT_SET_AUTO_AI)
4       4     int32 LE   player_id   slot + 1 (1..10，即 player_num_id / Moba.BattlePlayer.PlayerId)
8       4     int32 LE   frame_cnt   当前广播帧的权威 frame_no
12      4     int32 LE   t1          1 = 开启 AI 自动托管；0 = 关闭托管交回玩家手控
16      4     int32 LE   t2          0
20      4     int32 LE   t3          0
24      4     int32 LE   t4          0
28      4     int32 LE   t5          0
32      4     int32 LE   t6          0
36      4     int32 LE   t7          0
```

### 6.4 `0x32 MSG_REPLAY_REQ` 与 `0x33 MSG_REPLAY_RESP`
- `0x32 MSG_REPLAY_REQ`（C -> S，8 字节）：`[4B uint32 BE from_frame][4B uint32 BE to_frame]`（`to_frame = 0` 表示拉取至服务端最新帧）。
- `0x33 MSG_REPLAY_RESP`（S -> C）：`[4B uint32 BE from_frame][4B uint32 BE latest_server_frame][2B uint16 BE frame_count][1B uint8 has_more][连续拼接的 frame_count 个 MSG_FRAME_BROADCAST Payload]`。
