# 《全民超神》原版「创建房间 / 加入房间」链路深度逆向与原生接管技术规范 (v2)

本文档基于对 `base.apk.1` 与 `game-adventure-v55-merged-a16.apk` 内 `Assembly-CSharp.dll` 的 `monodis` 全量反编译及 `assets/bin/Data/*` 二进制预制体扫描编制，零猜测记录原版房间 UI 链路与 v2 原生联机接管方案。

---

## 1. `PVPSystemCtrl`（「对战模式」面板）卡片状态与底部按钮绑定

### 1.1 玩法滑选卡片与模式映射
- `PVPSystemCtrl` 通过 `UICenterOnChild centerOnChild` + 静态字段 `public static int selectIndex` 追踪当前滑选卡片，并提供公有实例方法 `public PVPSystemCtrl.PVPMODE_TYPE GetCurPVPMode()`（遍历 `togList` 中挂载的 `PVPItemScale`，匹配 `item.index == PVPSystemCtrl.selectIndex` 返回 `item.modeType`）。
- `PVPSystemCtrl.PKMode` 分为 `Battle = 0`（对战模式）与 `Fun = 1`（娱乐模式）。
- `PVPMODE_TYPE` 到联机服务端 `(mode, map_id)` 的精确映射表：

| `PVPMODE_TYPE` 枚举值 | 界面卡片 | 服务端 `mode` | 服务端 `map_id` | 原生 `CurEnterMainlandID` |
| :--- | :--- | :--- | :--- | :--- |
| `PVPMODE_TYPE_1v1 (0)` | 1v1 单挑 | `"1v1"` | `1` | `1900` |
| `PVPMODE_TYPE_3v3 (1)` | 3v3 乱斗 | `"3v3"` | `3` (规范地图 ID `2/3`) | `2` |
| `PVPMODE_TYPE_5v5 (2)` | 5v5 超神峡谷（小） | `"5v5"` | `1901` | `1903` |
| `PVPMODE_TYPE_big5v5 (3)` | 5v5 超神峡谷（大/HD） | `"5v5"` | `1902` | `1902` |
| `PVPMODE_TYPE_RANDOM_PVP (5)` | 5v5 大乱斗 | `"5v5"` | `1902` | `1902` |
| `PVPMODE_TYPE_CLONE (6)` | 5v5 克隆大作战 | `"5v5"` | `1902` | `1902` |
| `PVPMODE_TYPE_UNLIMITED (7)` | 5v5 无限火力 | `"5v5"` | `1902` | `1902` |

### 1.2 底部按钮字段与点击回调全表（`PVPSystemCtrl::OnShow` 实测）
`base.apk.1` 与 `v55` 原离线补丁**未改写** `CreateMobaTeam`、`BigCreateMobaTeam`、`ReqMobaTeam` 及各 `Team*Fuc`（原离线补丁仅接管了 `PVE*Fuc` / 排位 `GodxRankedLocal` / 竞技场 `GodxModesLocal`；原组队与建房按钮仍指向已停服的 `BattleServerLogicCtrl::SendCreateTeam` -> `NetConnectMgr::SendMsg(CSMsgID=0x59)`）：

| 卡片模式 | 人机对战（保留离线单机） | 好友组队 | 系统匹配 | 创建房间（v2 原生接管） | 加入房间（v2 原生接管） |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **1v1 单挑** | `pvEBtn_1` → `PVE1Fuc` | `TeamBtn_1` → `Team1Fuc` *(v2 兼作 1v1 建房入口)* | `pvpBtn_1` → `PVP1Fuc` | *(卡片仅 3 钮，由 `Team1Fuc` 承接)* | *(任意卡片点加入房间均可按 6 位码自动匹配 1v1)* |
| **3v3 乱斗** | `pvEBtn_3` → `PVE3Fuc` | `TeamBtn_3` → `Team3Fuc` *(v2 兼作 3v3 建房入口)* | `pvpBtn_3` → `PVP3Fuc` | *(卡片仅 3 钮，由 `Team3Fuc` 承接)* | *(任意卡片点加入房间均可按 6 位码自动匹配 3v3)* |
| **5v5 峡谷(小)** | `PvcBtn_5` → `PVE5Fuc` | `TeamBtn_moba` → `TeamMobaFuc` | `pvpBtn_moba` → `PVPMobaFuc` | `pvpBtn_createTeam` → `CreateMobaTeam` (`1901`) | `pvpBtn_reqTeam` → `ReqMobaTeam` |
| **5v5 峡谷(大)** | `BigPvcBtn_5` → `BigPVE5Fuc` | `BigTeamBtn_moba` → `BigTeamMobaFuc` | `BigpvpBtn_moba` → `BigPVPMobaFuc` | `BigpvpBtn_createTeam` → `BigCreateMobaTeam` (`1902`) | `BigpvpBtn_reqTeam` → `ReqMobaTeam` |
| **5v5 大乱斗** | — | `dld_t` → `DLDTeamFuc` | `dld_p` → `DLDPlayerFuc` | `dld_createTeam` → `DLDCreateTeam` | `dld_reqTeam` → `DLDReqTeam` |
| **5v5 克隆** | — | `clone_t` → `CloneTeamFuc` | `clone_p` → `ClonePlayerFuc` | `clone_createTeam` → `CloneCreateTeam` | `clone_reqTeam` → `CloneReqTeam` |
| **5v5 无限火力** | — | `unlimt_t` → `UnlimtTeamFuc` | `unlimt_p` → `UnlimtPlayerFuc` | `unlimt_createTeam` → `UnlimtCreateTeam` | `unlimt_reqTeam` → `UnlimtReqTeam` |

---

## 2. 原生房间相关 UI 面板全面体检结果

| 类名 | `UIEntryFun` / `UIManager` 接口名 | 预制体路径与 APK 实存验证 | 真实职责与可用性结论 |
| :--- | :--- | :--- | :--- |
| **`PVPRoomTipsCtrl`** | `"PVPRoomTips"` | `moba/Prefabs/UI/PVPSystem/PVPRoomTips`（**实存于 APK**） | **原版「加入房间」输入弹窗**！原生自带 NGUI `UIInput idTxt`、`UILabel title`、`UILabel enterTxt`、`enterBtn`（`EnterFuc`）、`cancelBtn`/`closeBtn`（`ClosePanel`）。可直接 100% 原生复用输入 6 位房间码（并支持输入 `IP:Port` 切换联机服务器）！ |
| **`PVPTeamPanelCtrl`** + `PVPTeamEntryLogic` | `UIEntryFun.PVPTEAM_ENTRY (0x1d)` / `"UI_PVPTeamPanel"` | `moba/Prefabs/UI/PVPSystem/PVPType01`（**实存于 `assets/bin/Data/2b2991383af40ff4c98d5026185446ac`**） | **原版正式自定义开房间主界面**！由 `BattleServerLogicCtrl::BackCreateTeam` -> `NotifyTeamInfo` 唤起。内置 `playerList[0..4]` 五套容器，其中 **`playerList[3]`（当 `iType=9, bIsRoom=1` 时激活）为原生左右红蓝双阵营 10 槽位开黑房间布局**，自带 `UILabel playerId`（房间号显示）、`mapTxt`、`titleTxt`、`enterTxt`、`fBtn`（`SendMATCH` 开始按钮）、顶部 `Money` 返回键（`BackFuc` 退出房间）及 `PVPPlayerItem` 槽位组件（`hostTxt` 房主标、`nameTxt`、`playerHead`、`noPlayerObj` 空位、`closeBtn`、`darg` 换位）。 |
| **`PVPRoomWaitCtrl`** | `"PVPRoomWait"` | `moba/Prefabs/UI/PVPSystem/PVPRoomWait`（**实存于 APK**） | 原生房间申请/连接等待遮罩小面板（含计时 `UILabel timeTxt`）。 |
| **`PVPHeroSelectCtrl`** | `UIEntryFun.PVT_HEROSELECT (0x29)` | **实存于 APK**（离线人机选人同款 3D 选人页） | **原版 3D 英雄与皮肤选择界面**！拥有完整 3D 模型旋转展示（`heroModel.heroId` / `heroModel.heroSkin`）、左右两队头像栏（`myTeam` / `enemyTeam`）、宝石页选择（`stoneCtrl`）与确认开战按钮（`CheckStart`）。 |
| `TeamRoomPanelCtrl` + `TeamRoomEntryLogic` | `"TeamRoomPanel"` | `moba/Prefabs/UI/TeamRoom/TeamRoomPanel`（实存但未注册进 `PVPSystemCtrl` 链路） | 早期旧版开发测试面板（含明文 `chatinput` 和内置英雄格子），正式版已被 `PVPTeamPanelCtrl` + `PVPHeroSelectCtrl` 取代。 |
| `GildCreateRoomCtrl` | 公会战队赛子面板 | 战队赛积分展示页 | 仅用于公会战队匹配展示战绩积分，非自定义房间面板。 |

---

## 3. v2 原生全链路接管架构（零黑框弹窗、零 `GUI.matrix`）

1. **「创建房间」原生流转**：
   - 拦截 `PVPSystemCtrl` 的 `CreateMobaTeam`（`5v5` `1901`）、`BigCreateMobaTeam`（`5v5` `1902`）、`DLDCreateTeam`/`CloneCreateTeam`/`UnlimtCreateTeam`（`5v5` `1902`）以及 1v1/3v3 卡片的 `Team1Fuc`（`1v1` `1`）、`Team3Fuc`（`3v3` `3`）。
   - 自动读取玩家游戏内真实角色名（`RoleInfoCache.playerBase.szName`），连接 `42.194.211.103:19100` 发送 `MSG_CREATE_ROOM_REQ`（原生 `TipsMgr.ShowSysTips` 提示连接状态）。
   - 收到 `CREATE_ROOM_RESP` / `ROOM_STATE` 后，构造 `CSTeamInfoNotify`（`iType=9, bIsRoom=1` 以启用原生左右红蓝双队 `playerList[3]` 布局；1v1/3v3 自动隐藏多余空槽位，仅展示 `1v1` 左右各 1 槽或 `3v3` 左右各 3 槽，`5v5` 展示左右各 5 槽），写入 `BattleServerLogicCtrl.teamInfoData` 并调用 `UIEntryMgr.Instance.Entry(UIEntryFun.PVPTEAM_ENTRY, null)` 打开原版房间面板 `PVPTeamPanelCtrl`！
2. **「加入房间」原生流转（100% 复用原版 NGUI `PVPRoomTipsCtrl`）**：
   - 玩家点下排「加入房间」（`ReqMobaTeam` / `DLDReqTeam` / `CloneReqTeam` / `UnlimtReqTeam`）→ 原生打开 `PVPRoomTips` 弹窗。
   - 在 `PVPRoomTipsCtrl::OnShow` 钩子中放开 `idTxt` 输入长度与校验（`validation = None`, `characterLimit = 32`），提示输入 6 位房间码（同时支持高级用法：输入 `IP:端口` 如 `192.168.1.5:19100` 点确定即可切换联机服务器地址并弹出原生 Toast 反馈！）。
   - 在 `PVPRoomTipsCtrl::EnterFuc` 钩子中读取 `idTxt.value`：若为 6 位数字房间码，立即连接服务器发送 `MSG_JOIN_ROOM_REQ`，收到响应后自动关闭 `PVPRoomTips` 并进入同一个原生房间界面 `PVPTeamPanelCtrl`。
3. **原生房间内交互（`PVPTeamPanelCtrl`）**：
   - **房间号与 Ping 实时显示**：在原生 `playerId` 标签显示 `房间号: 482910  (24ms)`，在 `mapTxt` 显示模式地图与 `[空位补人机:开/关]`（点击地图图标 `ShowMap` 或邀请按钮 `InvateMobaTeam` 可一键切换补人机开关并弹原生 Toast）。
   - **换边 / 指定槽位**：点击红蓝任意空槽位（`noPlayerObj`）或拖拽头像释放（拦截 `BattleServerLogicCtrl::SendTeamChgPos`），直接发送 `MSG_SWITCH_TEAM_REQ`（携带精确 `target_slot` 与 `target_team`），全员实时同步槽位。
   - **退出房间**：点击左上角原版返回箭头触发 `PVPTeamPanelCtrl::BackFuc`（拦截 `BattleServerLogicCtrl::SendTeamQuit`），发送 `MSG_LEAVE_ROOM_REQ` 并调用 `UIEntryMgr.Instance.Exit()` 平滑退回「对战模式」页面。
4. **原生 3D 选人（`PVPHeroSelectCtrl`）与开局闭环**：
   - 房主在 `PVPTeamPanelCtrl` 点击原版 **「开始游戏」**（`SendMATCH`）：通过 `SELECT_HERO_REQ(summoner_skill_2=1, ready=false)` 广播通知全房间成员同步转入原版 **3D 选人界面 `PVPHeroSelectCtrl`**（`UIEntryFun.PVT_HEROSELECT`）。
   - 各玩家在原版 3D 选人页自由选英雄、切换 3D 皮肤模型、选宝石页；点击原版确认按钮（`PVPHeroSelectCtrl::CheckStart`）后发送 `MSG_SELECT_HERO_REQ(hero_id, skin_id, ready=true)`：
     - **单人房主测试**：房主点确认即刻全员就绪，自动发出 `MSG_START_MATCH_REQ(fill_ai)`，直接进入原版 Loading 页（`PVP5V5Loading` / `PVP3V3Loading`）与 15Hz 联机帧同步战场！
     - **多人联机开黑**：队员点确认后显示原生等待提示并实时同步已锁定状态；全员确认完成（或房主已就绪后再次点开始强制开局）时房主自动发出 `MSG_START_MATCH_REQ` 同步进加载页与战场。
5. **局内极简物理像素 HUD（零 `GUI.matrix`、零 `GUILayout`）**：
   - 彻底删除顶部「联机开黑」悬浮按钮与大黑框大厅；仅在联机战斗局内使用 `GUI.matrix = Matrix4x4.identity` + `Screen.width / Screen.height` 物理像素绘制顶部紧凑 `BLUE#1 | 24ms | F:120` 与 `AI:OFF/ON` 托管按钮，在 `3192×1368` 等全面屏上触控坐标 100% 零偏移。
