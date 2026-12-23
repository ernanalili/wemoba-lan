# 《全民超神》WeMOBA LAN 真实协议陪测机器人使用指南 (`lan-bot-tester.mjs`)

`wemoba-lan/tools/lan-bot-tester.mjs` 是零第三方依赖（纯 Node.js 原生 `node:net` / `node:buffer` / `node:crypto`）的真实联机协议陪测与实时诊断工具，与正式服 `wemoba-lan/server/src/protocol.ts`、`room_manager.ts` 及手机端补丁 `LanProtocol.cs`、`WemobaLanSession.cs`、`WemobaLanLockstepDriver.cs` **100% 字节级对齐**。只需一台手机，即可完成多真人建房、加房、换边、房间聊天、3D 选人锁定、15Hz 帧同步战斗（含 40B `comm_sync_struct` LVL3 AI 托管或摇杆移动帧）与断线重连追帧全流程实测。

## 一、在本对话窗口与 Gemini 直接联机陪测（最省心用法）

直接在当前 Gemini App 对话窗口发一句话即可，例如：
- `我建房了，房号 123456，进红队选堕落天使陪我测 5v5`
- `房号 654321，拉 3 个真人机器人进来（1 蓝 2 红）陪我测 1908 大乱斗`
- `我进局内了，帮我模拟对面真人断线 4 秒再重连追帧，看看有没有卡顿或失步`
- `帮我查一下刚才进房/开局为什么报错`

> 注：连接公网联机服（默认 `42.194.211.103:19100`，或 `--host moba.920xingke.com`）时，若 Gemini App 弹出一次本地命令联网授权确认框，点确认即可立即连入房间。

## 二、常用一键命令速查（本机终端也可直接运行）

> macOS Homebrew 环境可直接用 `node`（或 `/opt/homebrew/bin/node`）。

### 1. 手机端建房 -> 机器人零口令加入陪测（推荐，免输开房口令）

```bash
# 1v1 / 3v3 / 5v5 / 娱乐模式通用：1 名机器人进红队，打招呼并在你点“开始选人”后自动锁定英雄
node wemoba-lan/tools/lan-bot-tester.mjs \
  --join 123456 --team 2 --hero 56 --auto-ready \
  --chat "红队陪测已就位，点开始选人吧！"

# 一次拉起 3 名模拟真人玩家加入你的 5v5 / 1908 大乱斗 / 1913 无限火力 / 1914 克隆房间
node wemoba-lan/tools/lan-bot-tester.mjs \
  --join 123456 --bots 3 --auto-ready \
  --chat "3名陪测员全部进房就绪！"

# 进局内后在第 30 帧自动模拟断线 4 秒（触发服务端 2s 宽限期后注入 40B AI 托管帧），再自动 RECONNECT_REQ + REPLAY_REQ 追帧恢复
node wemoba-lan/tools/lan-bot-tester.mjs \
  --join 123456 --team 2 --hero 23 --auto-ready \
  --simulate-disconnect 4 --disconnect-at-frame 30
```

### 2. 机器人主动建房 -> 手机端输入 6 位房间号加入

> 若正式服配置了 `CREATE_ROOM_SECRET`，需传 `--secret <口令>`（或先 `export CREATE_ROOM_SECRET=...`，日志全程不回显口令）。手机端进房后，直接在**游戏房间聊天框**发送 **`!选人`**（或 **`选人`**），机器人房主就会立即拉起手机端进入 3D 选人界面，并在你锁定英雄后自动开局！

```bash
# 创建 5v5 超神峡谷大地图 (1902) 房间
node wemoba-lan/tools/lan-bot-tester.mjs --create --mode 5v5 --secret "<口令>" --auto-start

# 创建 5v5 经典小地图 (1901) 房间
node wemoba-lan/tools/lan-bot-tester.mjs --create --mode 5v5-small --secret "<口令>" --auto-start

# 创建 1v1 (map=1) / 3v3 (map=1) 房间
node wemoba-lan/tools/lan-bot-tester.mjs --create --mode 1v1 --secret "<口令>" --auto-start
node wemoba-lan/tools/lan-bot-tester.mjs --create --mode 3v3 --secret "<口令>" --auto-start

# 创建 1908 试炼深渊大乱斗 / 1913 无限火力 / 1914 克隆大作战房间
node wemoba-lan/tools/lan-bot-tester.mjs --create --mode 1908 --secret "<口令>" --auto-start
node wemoba-lan/tools/lan-bot-tester.mjs --create --mode 1913 --secret "<口令>" --auto-start
node wemoba-lan/tools/lan-bot-tester.mjs --create --mode 1914 --hero 38 --secret "<口令>" --auto-start
```

### 3. 本机零扰动三轮全链路隔离自测（不触碰正式服）

```bash
node --check wemoba-lan/tools/lan-bot-tester.mjs
node wemoba-lan/tools/lan-bot-tester.mjs --self-test
```

## 三、游戏内房间聊天遥控指令 & 终端实时交互命令

### 1. 手机端在游戏房间聊天框直接发送（当机器人也在房间时）
- `!选人` / `选人` / `!select`：让房主机器人立即切入 3D 选人阶段（手机端自动跳进 3D 选人台）并开启全员锁定自动开局
- `!大厅` / `!back`：让房主机器人从 3D 选人退回房间大厅
- `!开` / `!开始` / `!start`：让房主机器人立即发送 `START_MATCH_REQ`
- `!换边` / `!team`：让 1 号陪测机器人立刻切换蓝/红阵营
- `!准备` / `!ready`：让 1 号陪测机器人锁定就绪

### 2. 终端标准输入实时命令（运行期间敲命令回车）
- `status`：查看所有机器人的房号、槽位、阵营、当前连续帧号、RTT、重连与报错计数
- `team 1` / `team 2`：全体机器人切到蓝队(`1`)或红队(`2`)
- `slot <0..9>`：1 号机器人切到指定空闲槽位
- `hero <heroId> [skinId]`：更换出战英雄与皮肤（如 `hero 38 10381` 斗战神、`hero 23 10231` 玉面剑魔、`hero 56 10561` 堕落天使）
- `stage 1` / `stage 0`：进入 / 退出 3D 选人阶段信号（`summoner_skill_2`）
- `ready` / `unready`：锁定准备 / 取消准备
- `chat <文本>`：在房间内发送实时聊天消息
- `start`：房主机器人立即发送 `START_MATCH_REQ`
- `ai on` / `ai off`：局内发送 40B `CMD_EXT_SET_AUTO_AI`（`cmd_id=21`），让机器人的英雄开启完整 LVL3 AI 真打或切回手控
- `move` / `stop`：局内发送 40B `MoveForward`（`cmd_id=2`）/ `MoveEnd`（`cmd_id=3`）摇杆移动帧
- `drop [秒数]`：局内立即模拟断线 `N` 秒后执行 `RECONNECT_REQ` + `REPLAY_REQ` 追帧
- `end [1|2]`：发送 `END_MATCH_REQ` 结算当前对局
- `quit` / `leave`：优雅发送 `LEAVE_ROOM_REQ` 离房并退出进程

## 四、局内帧输入模式说明（`--battle-input`）

- **`auto-ai`（默认，强烈推荐真机陪玩使用）**：收到 `BATTLE_START` 后在第 3 帧自动发送一条 40B 小端 `comm_sync_struct`（`cmd_id=21, player_id=slot+1, t1=1`），让你手机上的陪测真人英雄激活原版公平满智商 `BevAI_MODE_LVL3` 行为树（自动对线、买装、放技能，100% 跨机确定零失步）。
- **`move`**：每隔 15 帧周期发送真实 40B `MoveForward`（`cmd_id=2`）与 `MoveEnd`（`cmd_id=3`）帧输入，适合观察纯网络摇杆同步。
- **`idle`**：局内不发 `FRAME_INPUT`，仅维持 `PING/PONG` 心跳并实时校验每一帧 `FRAME_BROADCAST` 连续性与队友发来的操作指令解码。
