# WeMOBA LAN / 异地开黑联机服务端（`wemoba-lan/server`）

《全民超神》异地多人联机服务端（支持 `1v1` / `3v3` / `5v5` 好友建房开黑、V55 真实英雄与合法非原皮确定性人机补位、6 槽宝石与双召唤师技能同步、固定 Tick 锁步帧同步、断线自动 40 字节 `cmd_id=21` AI 托管与重连补帧恢复手控）。

## 1. 架构特性

- **零运行时第三方依赖**：基于 Node.js 22 标准库（`node:net`、`node:http`、`node:crypto`）+ 严格模式 TypeScript 编写，运行时 `node_modules` 为零，常驻内存（RSS）约 `25~50 MB`。
- **对齐 V55 游戏真实数据**：
  - 按模式自动映射真实 `MobaResDBMeta.MainlandPlayType`（`1v1 -> 5`、`3v3 -> 3`、`5v5 -> 9`）与真实 `MapDesc.iID`（`1v1 -> 1`、`3v3 -> 1`、`5v5 -> 1901`，支持 `1902` MOBA大地图等覆盖）。
  - 槽位下发权威 `player_num_id = slot + 1`（`1..10`，直通客户端 `Moba.BattlePlayer.PlayerId`）、归一化 6 槽宝石 `stone_ids`（默认 `[0,0,0,0,0,0]`）及双召唤师技能（`summoner_skill_id`、`summoner_skill_2`）。
  - 内置经 V55 APK 四重核验（`HeroDesc` ∩ `HeroSkinDesc` ∩ `HeroCache::HasRosterPortrait` ∩ `H_R_<hero>_<skin>.bytes`）的 **56 位正式英雄与合法非原皮 `skin_id` 池**（`src/hero_roster.ts`），开局人机补位保证全场 10 人英雄不重复且多端皮肤 100% 合法一致。
- **确定性锁步透传 + 断线自动 AI 托管**：
  - 客户端上报的 `0x30 MSG_FRAME_INPUT` 单条指令作为不透明 `[]byte` 原样透传并按 `(frame_no, player_slot)` 升序广播。
  - 局内真人掉线超过 `AUTO_AI_GRACE_MS`（默认 `2000ms`）仍未重连时，服务端在下一帧自动注入 40 字节 Little-Endian `Moba.comm_sync_struct`（`cmd_id=21 CMD_EXT_SET_AUTO_AI, player_id=slot+1, frame_cnt=frame_no, t1=1`）广播并写入帧历史；玩家重连后自动注入 `t1=0` 交回手控。

## 2. 目录结构

```text
wemoba-lan/server/
├── Dockerfile              # 多阶段构建（node:22-alpine，运行阶段零 node_modules）
├── docker-compose.yml      # 腾讯云独立目录部署编排（mem_limit: 256m, 19100/19101）
├── package.json            # 项目脚本与开发期类型检查配置
├── tsconfig.json           # TypeScript 严格模式编译配置
├── PROTOCOL.md             # 客户端补丁对接用完整二进制与 JSON 协议规范（v1.1）
├── README.md               # 构建、验证与部署说明
├── src/
│   ├── index.ts            # 进程入口与 SIGINT/SIGTERM 优雅停机
│   ├── config.ts           # 环境变量解析与禁占 80/443 端口保护
│   ├── hero_roster.ts      # V55 APK 四重核验的 56 位真实英雄与合法非原皮皮肤池
│   ├── protocol.ts         # TCP 分帧解码器、JSON 控制载荷与 40B comm_sync_struct 编解码器
│   ├── room_manager.ts     # 房间状态机、真实人机补位、加载屏障、锁步引擎、断线托管与补帧
│   └── server.ts           # TCP 联机服务 + 只读运维 HTTP 服务
└── test/
    └── e2e_verify.ts       # 5v5 双客户端 + 8 真实人机 + stone_ids + 60 帧一致性 + 断线 40B 托管与重连补帧验证
```

## 3. 本地构建、运行与端到端验证

```bash
cd wemoba-lan/server

# 1. 静态类型严格检查（零报错）
npm run typecheck

# 2. 编译 TypeScript 到 dist/（纯标准库 ESM JS）
npm run build

# 3. 运行编译产物的 5v5 全链路端到端模拟联机验证
npm run test:e2e:dist

# 4. 启动本地联机服务端（默认 TCP 19100 / HTTP 19101）
npm start
```

运维状态检查命令：

```bash
curl -s 127.0.0.1:19101/healthz
curl -s 127.0.0.1:19101/rooms
```

## 4. 腾讯云轻量服务器（Ubuntu 24.04）Docker Compose 部署

1. 将 `wemoba-lan/server` 上传至服务器独立目录（例如 `/opt/wemoba-lan-server`）。
2. 在腾讯云防火墙放行 **`TCP 19100`**（`TCP 19101` 建议仅限本机或运维白名单访问；绝不占用宿主机 `80 / 443` 端口）。
3. 构建并后台启动容器：

```bash
cd /opt/wemoba-lan-server
docker compose up -d --build
docker compose ps
curl -s 127.0.0.1:19101/healthz
```

## 5. 环境变量说明

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `TCP_ADDR` | `0.0.0.0:19100` | 主联机 TCP 监听地址与端口（严禁设为 `80` 或 `443`） |
| `HTTP_ADDR` | `0.0.0.0:19101` | 运维只读 HTTP 监听地址与端口（提供 `/healthz` 与 `/rooms`） |
| `TICK_MS` | `66` | 局内锁步固定帧间隔毫秒数（`66ms` 约 15Hz） |
| `LOAD_TIMEOUT_MS` | `20000` | 开局加载屏障最大等待毫秒数（超时自动放行防卡死） |
| `AUTO_AI_GRACE_MS` | `2000` | 局内真人断线后自动注入 40B `cmd_id=21 (t1=1)` AI 托管帧的宽限毫秒数 |
| `HEARTBEAT_TIMEOUT_MS` | `30000` | 客户端静默死连接超时剔除毫秒数 |
| `HEARTBEAT_SWEEP_MS` | `5000` | 服务端死连接巡检周期毫秒数 |
| `ABANDONED_MATCH_TTL_MS` | `60000` | 对局中全员掉线后的房间保留等待重连宽限毫秒数 |
| `MAX_ROOMS` | `200` | 单实例最大并发房间数上限 |
| `MAX_FRAMES_PER_MATCH` | `54000` | 单局最大缓存帧数上限（15Hz 下约 60 分钟） |
| `MAX_CMDS_PER_PLAYER_PER_TICK` | `64` | 单个玩家在单帧窗口内允许提交的最大操作命令条数 |
