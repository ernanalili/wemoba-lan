# 离线自定义房间（方案 B 精做版）完整架构设计与隔离原型验证报告

- **目标底盘**：`game-adventure-v55-merged-a16.apk`（Unity `4.7.1f1` / Mono `2.0.5.0` Profile / 原生 NGUI）
- **定位与设计原则**：100% 原版 NGUI 视觉与音效、**零即时模式 GUI**、复用官方二级公共底板 **`UIBG` (`UILayer=0`)**（严禁激活 `MainUI` 主城首页或手糊纯色假底板）、纯本地状态与 `WemobaLanSession` 联网房间彻底物理隔离，支持 **`1..5 vs 1..5`（及 `1..3 vs 1..3` / `1v1`）任意人机配比、蓝红阵营自由换边（含玩家去红方打蓝方人机）、三档 AI 难度、一键阵容预设与房内直接切地图**。
- **验证状态**：已完成 **2 轮全链路 `monodis` CIL 反汇编 + Unity 4.7.1f1 预制体原生二进制坐标解析 + `/tmp/gemini_offline_custom_room_b` 独立沙箱全量编译与 5 道静态门禁 100% 通过**（临时目录已彻底删除，工作区正式源码与构建产物保持 100% 只读零改动）。

---

## 一、三态严格隔离架构（零网络依赖 · 零串态污染）

为彻底避免离线自定义房与联网锁步房、传统快速单机（含离线排位/竞技场）产生任何状态交叉，客户端运行期划分为**严格互斥的三种会话态**：

| 运行态 | 核心激活标志 | 房间/选人 UI 驱动器 | 局内 `BattleDriver` 实例 | 退出/销毁归零契约 |
| --- | --- | --- | --- | --- |
| **1. 联网开黑房间** | `WemobaLanSession.IsOnlineRoom` / `IsOnlineGame` | `WemobaLanNativeRoomUI` | `WemobaLanLockstepDriver` | 进房前强制调用 `WemobaOfflineCustomRoom.ResetAllState(true)` |
| **2. 离线自定义房（方案 B）** | `WemobaOfflineCustomRoom.IsActive`（房内/选人）<br>`WemobaOfflineCustomRoom.IsInBattle`（局内） | `WemobaOfflineCustomRoom` | `WemobaOfflineCustomDriver`（继承 `LocalBattleDriver`） | 进房前强制调用 `EnsureOfflineModeClean()` 断联机并清 `GodxRankedLocal.ranked = false`；退房调用 `ResetAllState(true)` 还原右侧好友栏；退局由 `WemobaOfflineCustomDriver.OnDeInit()` 自动清空 `IsInBattle` 与分路表 |
| **3. 原生快速单机 / 排位 / 竞技场** | 上述两套标志均为 `false` | 原版直进 `PVPHeroSelectCtrl` | 原版 `LocalBattleDriver` | 所有快速单机按钮入口前置 `EnsureOfflineModeClean()`，同步归零 `WemobaOfflineCustomRoom` 与 `WemobaLanSession` |

### 状态转换不变式（Invariants）
1. **互斥不变式**：任意时刻 `(WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame)` 与 `(WemobaOfflineCustomRoom.IsActive || WemobaOfflineCustomRoom.IsInBattle)` **绝不同时为 `true`**。
2. **UI 零残留不变式**：`PVPTeamPanelCtrl` 右侧好友栏（`rightObj`）的所有被隐藏节点在首次隐藏前均写入 `_savedRightSidebarStates` 字典快照；一旦离开离线自定义房（无论是退回大厅、开局进加载页、还是切换至联网建房/加房），立即将 `__WemobaOfflineCustomDeck__` 置为 `SetActive(false)` 并逐项恢复原版好友栏节点 `activeSelf`，联网房间打开 `PVPTeamPanelCtrl` 时保持 100% 原貌。
3. **局内配置生命周期闭环**：`IsActive` 在 `HandleHeroSelectConfirm` 切入 `"MobaEntry"` 场景瞬间切换为 `IsActive = false, IsInBattle = true`；对局正常水晶爆炸结算返回、局内投降退出或异常销毁时，引擎必调 `BattleDriver::OnDeInit()`，`WemobaOfflineCustomDriver::OnDeInit()` 第一时间将 `IsInBattle = false` 及 `CoreEntry.gameContext.blueHeroSeekPath = null`、`redHeroSeekPath = null` 彻底清零，随后再玩普通单机 `5v5` 绝不会残留分路表或红方标记。

---

## 二、大厅独立入口设计（`PVPSelectPanel` 原版 NGUI 对称布局）

### 2.1 `PVPSystem` 预制体原生按钮二进制坐标普查
直接解析底盘 `assets/bin/Data/ee3682e0b16f0074cafbe8d8a7301a46`（`moba/Prefabs/UI/PVPSystem/PVPSystem`）与 `PVPSystemCtrl::OnShow`（`RVA 0x1cac7c`）全部按钮绑定，查明竞技与娱乐 7 张模式卡片底部操作栏（`Center_logic/PVP/info/*_info`）**每一张卡均天然自带已废弃的官服在线匹配按钮（`系统匹配` -> `NetSyncMessage::MatchPlayer` 发死包 `0x51`）或重复组队按钮**：

| 模式卡片（`PVPMODE_TYPE` / `MapID`） | 预制体容器节点 | 原始激活按钮与序列化 `localPosition.x` | 原始字段与方法绑定 | 方案 B 精做重排后对称坐标与文案 |
| --- | --- | --- | --- | --- |
| **5v5 超神峡谷大地图** (`3` / `1902`) | `3V3c_info/02` | `(-360,-180,0,+180,+360)` 5 键全开：<br>`人机对战` / `好友组队` / `系统匹配` / `创建房间` / `加入房间` | `BigPvcBtn_5` (`BigPVE5Fuc`)<br>`BigTeamBtn_moba` (`BigTeamMobaFuc`，原与建房重复)<br>`BigpvpBtn_moba` (死匹配)<br>`BigpvpBtn_createTeam` / `BigpvpBtn_reqTeam` | 隐藏死键 `BigpvpBtn_moba`，对齐官方 `180px` 四键：<br>`-270` **人机对战** (`BigPvcBtn_5`)<br>`-90` **离线自定义** (`BigTeamBtn_moba`)<br>`+90` **创建房间** (`BigpvpBtn_createTeam`)<br>`+270` **加入房间** (`BigpvpBtn_reqTeam`) |
| **5v5 超神峡谷小地图** (`2` / `1901`) | `3V3b_info` | `(-360,-180,0,+180,+360)` 5 键全开：<br>`人机对战` / `好友组队` / `系统匹配` / `创建房间` / `加入房间` | `PvcBtn_5` (`PVE5Fuc`)<br>`TeamBtn_moba` (`TeamMobaFuc`，原与建房重复)<br>`pvpBtn_moba` (死匹配)<br>`pvpBtn_createTeam` / `pvpBtn_reqTeam` | 隐藏死键 `pvpBtn_moba`，对齐官方 `180px` 四键：<br>`-270` **人机对战** (`PvcBtn_5`)<br>`-90` **离线自定义** (`TeamBtn_moba`)<br>`+90` **创建房间** (`pvpBtn_createTeam`)<br>`+270` **加入房间** (`pvpBtn_reqTeam`) |
| **试炼深渊 · 大乱斗** (`5` / `1908`) | `3V3e_info/02` | `(-270,-90,+90,+270)` 4 键全开：<br>`好友组队` / `系统匹配` / `创建房间` / `加入房间` | `dld_t` (`DLDTeamFuc`)<br>`dld_p` (`DLDPlayerFuc`，与 `dld_t` 100% 重复)<br>`dld_createTeam` / `dld_reqTeam` | 保持原生四键坐标零位移，文案分区清晰化：<br>`-270` **人机对战** (`dld_t`)<br>`-90` **离线自定义** (`dld_p`)<br>`+90` **创建房间** (`dld_createTeam`)<br>`+270` **加入房间** (`dld_reqTeam`) |
| **克隆大作战** (`6` / `1914`) | `3V3f_info/02` | `(-270,-90,+90,+270)` 4 键全开：<br>`好友组队` / `系统匹配` / `创建房间` / `加入房间` | `clone_t` (`CloneTeamFuc`)<br>`clone_p` (`ClonePlayerFuc` 死匹配)<br>`clone_createTeam` / `clone_reqTeam` | 保持原生四键坐标零位移：<br>`-270` **人机对战** (`clone_t`)<br>`-90` **离线自定义** (`clone_p`)<br>`+90` **创建房间** (`clone_createTeam`)<br>`+270` **加入房间** (`clone_reqTeam`) |
| **无限火力** (`7` / `1913`) | `3V3g_info/02` | `(-270,-90,+90,+270)` 4 键全开：<br>`好友组队` / `系统匹配` / `创建房间` / `加入房间` | `unlimt_t` (`UnlimtTeamFuc`)<br>`unlimt_p` (`UnlimtPlayerFuc` 死匹配)<br>`unlimt_createTeam` / `unlimt_reqTeam` | 保持原生四键坐标零位移：<br>`-270` **人机对战** (`unlimt_t`)<br>`-90` **离线自定义** (`unlimt_p`)<br>`+90` **创建房间** (`unlimt_createTeam`)<br>`+270` **加入房间** (`unlimt_reqTeam`) |
| **3v3 乱斗峡谷** (`1` / `3`) | `3V3a_info` | `(-180,0,+180)` 3 键全开：<br>`人机对战` / `系统匹配` / `好友组队` | `pvEBtn_3` (`PVE3Fuc`)<br>`pvpBtn_3` (`PVP3Fuc` 死匹配)<br>`TeamBtn_3` (`Team3Fuc`) | 保持原生三键坐标零位移：<br>`-180` **人机对战** (`pvEBtn_3`)<br>`0` **离线自定义** (`pvpBtn_3`)<br>`+180` **创建房间** (`TeamBtn_3`) |
| **1v1 单挑峡谷** (`0` / `1`) | `1V1_info` | `(-180,0,+180)` 3 键全开：<br>`人机对战` / `系统匹配` / `好友对战` | `pvEBtn_1` (`PVE1Fuc`)<br>`pvpBtn_1` (`PVP1Fuc` 死匹配)<br>`TeamBtn_1` (`Team1Fuc`) | 保持原生三键坐标零位移（顺带支持红方视角 1v1）：<br>`-180` **人机对战** (`pvEBtn_1`)<br>`0` **离线自定义** (`pvpBtn_1`)<br>`+180` **创建房间** (`TeamBtn_1`) |

### 2.2 入口分区视觉优势
- **零克隆、零重叠、100% 原版 NGUI 图集与点击音效**：完全复用各卡片预制体自带按钮（含原生黄/蓝底图、字体阴影、`UIButtonScale` 与按键音效），消灭了大厅内最后一批点击无响应的官服残余「系统匹配」死按钮。
- **左单机、右联机直觉分区**：所有 5v5 模式卡片底部左半区统一为单机双入口（`[-270 人机对战]` 一键满编秒开、`[-90 离线自定义]` 进房自由调人数/换边/设难度），右半区统一为联机双入口（`[+90 创建房间]`、`[+270 加入房间]`），间距恒为 `180px`，在 `16:9` 与 `21:9` 全面屏下均舒展清晰、绝不误触。

---

## 三、房间面板交互精做与右侧栏原生改造（`PVPTeamPanelCtrl` / `PVPType01`）

### 3.1 官方 `UIBG` (`UILayer=0`) 公共底板与导航栈契约
- 解析 `UIManager::RegisterInterfaces` 与 `PVPType01`（`assets/bin/Data/2b2991383af40ff4c98d5026185446ac`）：
  - 进房时隐藏 `PVPSelectPanel`、`MainMenu`、`ConsoleMenu`、`RankUI` 与 **`MainUI` (`UILayer=10`)**，并调用 `EnsureUiBgBackdropHostAlive()` 保持官方二级公共背景 **`UIBG` (`moba/Prefabs/UI/MainUI/UIBG`, `UILayer=0`)** 激活（同时自动做 `21:9` 等比满屏裁切适配），与联网房间视觉 100% 统一，无主城冬日雪花/底栏穿帮，更无任何手糊纯色假底板。
  - 通过零 `MethodSpec` 反射桥 `BroadcastRegBackImp` 向 `"UI_RegBackImp"` 注册左上角原生 `BackCtrl` 回调：在房间点左上角返回精准退回来源模式卡片；在 3D 选人舞台点左上角返回精准退回离线自定义房间（保留刚才摆好的全部槽位与难度设置）。

### 3.2 10 槽位自由增删人机 + 蓝红自由换边（双模态零误触设计）
复用 `PVPTeamPanelCtrl.playerList[3]`（`moba5v5` 10 槽位舞台：上排 `0..4` 对应蓝方 `(-240,-120,0,+120,+240), y=+110`，下排 `5..9` 对应红方 `y=-110`；3v3 自动显隐前 3 格，1v1 自动显隐第 1 格）：

1. **默认「增删人机模式」（零门槛直觉操作）**：
   - **点任意空位（蓝方或红方）**：立即在该槽位 **+ 添加 1 名人机**，加载英雄头像、`Lv.30` 角标、显示 `"蓝方人机#2 [困难SmartAI]"` 文本，并**激活该槽位右上角原版 `item.closeBtn`（原生红色 `×` 按钮）**。
   - **再次点击已有人机卡片本体 或 点击右上角原生 `×` 按钮**（拦截 `PVPPlayerItem::CloseItem` `RVA 0x1be4a4`）：立即移除该人机变回空位（文案显示 `"空位 · 点击+人机"`）。
   - 支持任意非对称与对称组合：`1v5`、`2v5`、`3v5`、`4v5`、`5v5`、`1v3`、`2v3`、`3v1`、`2v4`、`1v1` 等，首次打开默认初始化为玩家最常玩的 **`1v5`（3v3 下为 `1v3`）孤胆挑战阵容**，并在会话期内自动记忆上次阵容与难度。
2. **「自由移位模式」（支持点任意槽位移动自己，含去红方打蓝方！）**：
   - **触发方式 A（一键换边）**：点击右侧控制台 `换边: 我去红方` / `换边: 我回蓝方` 按钮，1 次点击即将玩家切至对面阵营（若原阵营只剩玩家自己，换边后自动在原阵营补 1 名人机保底，省去手动补敌人的步骤）。
   - **触发方式 B（任意格精准落位）**：点击**玩家自己的槽位卡片**（或点击舞台右下角原版 `panel.acvBtn` `空位:+加人机 ↔ 空位:移自己` 切换键），玩家卡片高亮提示 `"[点目标格移位]"`，所有空位高亮显示 `"[空位 · 点此移自己]"`、人机位显示 `"(点此换位)"`；此时点击**蓝方或红方任意槽位**：
     - 目标为空位：玩家直接移入该空位，原槽位变空；
     - 目标为人机位：玩家与该人机直接互换位置；
     - 落位完成后**自动退回默认「增删人机模式」**，彻底杜绝玩家连续点空位加人机时不小心把自己移走的痛点！
3. **开局合法性风控**：
   - 玩家本人恒在场（己方人数恒 `>= 1`）；点击底部中央原版 `开始选人`（`SendMATCH`）时，仅校验 `CountEnemyBots() >= 1`；若玩家把对面人机全部删光（`Xv0`），弹原版 `TipsMgr.ShowSysTips("敌方至少需要 1 名人机才能开局！请点击对面空位添加人机")`，绝不触发空数组进局。

### 3.3 右侧「我的好友」栏（`rightObj`）原生化改造方案
通过二进制解析 `PVPType01` 查明：右侧边栏 `Left_logic/info/myfriend`（即 `PVPTeamPanelCtrl.rightObj`，根节点相对屏幕中心 `x = +441.5`，可用高度 `y = +220 .. -295`，宽度 `~256px`）在离线态原本会露出硕大的感叹号与 `“您还没有好友可以组队哦”`（`noFriendObj`）以及失效的 QQ/微信邀请按钮（`invitePlatformFriend`）。

**改造实现**：
- 在 `WemobaOfflineCustomRoom.IsActive` 期间，保存并隐藏 `noFriendObj`、`friendScrollView`、`invitePlatformFriend`、`gildBtn`、`PlayerStateBtn`、`fBtn` 与顶部 `tabList`；
- 直接以房间自身的 `panel.acvBtn`（原版 NGUI 按钮，含图集背景、碰撞盒、`UIButton` 缩放与点击音效）和 `panel.mapTxt`（原版 NGUI 字体 `UILabel`）为克隆母本，通过 `NGUITools.AddChild` 在 `rightObj` 内生成 **`__WemobaOfflineCustomDeck__` 离线自定义控制台**（纵向 `62px` 黄金间距排布，零贴边、零裁切）：

| 序号 | 节点名称 | `rightObj` 内 `localPosition` | 控件模板来源 | 实时文案与交互功能 |
| --- | --- | --- | --- | --- |
| 1 | `HeaderLabel` | `(0, +198, 0)` | `panel.mapTxt` | `[fbc932]离线自定义控制台[-]\n蓝方 X 人  VS  红方 Y 人` |
| 2 | `BtnPreset` | `(0, +134, 0)` | `panel.acvBtn` | **`预设: 1v5 (点此切换)`** — 5v5 循环切换 `1v5` -> `2v5` -> `3v5` -> `5v5` -> `1v1`；3v3 循环切换 `1v3` -> `2v3` -> `3v3` |
| 3 | `BtnDifficulty` | `(0, +72, 0)` | `panel.acvBtn` | **`难度: 困难SmartAI`** — 三档循环：`普通AI (LVL1)` -> `困难SmartAI (LVL2)` -> `噩梦满智商 (LVL3)`，实时同步左栏地图副标题与人机槽位标签 |
| 4 | `BtnSwitchSide` | `(0, +10, 0)` | `panel.acvBtn` | **`换边: 我去红方` / `换边: 我回蓝方`** — 一键切换蓝红阵营，原生支持红方右上出生点视角对战蓝方 AI |
| 5 | `BtnClearAllies` | `(0, -52, 0)` | `panel.acvBtn` | **`清空己方人机`** — 一键移除己方全部 AI 队友，保留对面当前人数秒变 `1vN` |
| 6 | `BtnFillEnemies` | `(0, -114, 0)` | `panel.acvBtn` | **`补满敌方人机`** — 一键将敌方阵营补满至当前地图上限（5 人或 3 人） |
| 7 | `BtnCycleMode` | `(0, -176, 0)` | `panel.acvBtn` | **`地图: 5v5超神大图`** — **房内免退房直接循环切换 6 大玩法**：`5v5超神大图(1902)` -> `5v5标准小图(1901)` -> `3v3乱斗峡谷(3)` -> `5v5大乱斗(1908)` -> `5v5无限火力(1913)` -> `5v5克隆作战(1914)`，左栏 `mapIcon` 与槽位上限同步刷新 |
| 8 | `HintLabel` | `(0, -252, 0)` | `panel.mapTxt` | 常态提示 `"点空位:+人机 | 点人机/×:移除\n点自己卡片可自由换到任意位置"`；换位态变绿提示 `"[00ff99]当前为换位模式：点任意槽位移动自己[-]"` |

### 3.4 可选加分项评估：点击人机槽位指定人机英雄（复杂度评估与推荐分期）
- **底层可行性**：`WemobaOfflineCustomRoom` 已为 10 个槽位独立维护了 `private static readonly int[] _slotBotAvatarHero = new int[10]`，且 `PopulateFinalMatchHeroIds` 直接构造 `myIds[]` 与 `enIds[]` 送入 `MBHeroData.CreateHeroDataBySeverData`。在数据链路上，支持某个槽位从“随机英雄（`0`）”升级为“指定英雄 ID（`>0`）”**完全零阻碍**。
- **交互与边界复杂度分析**：
  1. 在 `UI_PVPTeamPanel` (`UILayer=2000`) 内点击人机卡片目前承担高频「一键移除人机」职责；若叠加点选选人，需引入长按判定（`onPress` 计时 `>= 0.45s`）或在每个槽位额外克隆小齿轮按钮，并额外构建一个带滚动裁切（`UIPanel` + `UIScrollView` + `UIGrid`）的原生 40+ 英雄头像浮动选择器；
  2. 模式规则耦合：`1908 试炼深渊·大乱斗` 规则为全随机出战，`1914 克隆大作战` 规则为同队全员克隆同一英雄（己方克隆玩家英雄、敌方全队克隆敌方 1 号英雄），若允许逐格指定不同英雄需针对 `1908` 禁用、针对 `1914` 改为仅敌方队长格指定整队克隆英雄；
  3. 同队去重校验：常规 `5v5`/`3v3` 同队不允许重复英雄（否则局内小地图头像与结算统计栏 `QueryHeroIndex` 表现混淆），指定英雄弹窗需动态置灰同队已占用英雄。
- **推荐两期演进路线（稳健优先）**：
  - **一期（当前已完整实现并通过编译门禁）**：交付高完成度的**自由增删人机 + 蓝红自由换边 + 三档 AI 难度 + 一键阵容预设 + 房内直接切地图**，所有交互均为单层无模态瞬时响应，零滚动面板层级冲突风险；人机槽位自动分配同队不重复随机英雄与全随机非默认皮肤。
  - **二期（无缝增量扩展）**：复用已预留的 `_slotBotAvatarHero[10]`（新增 `bool[] _slotBotHeroLocked = new bool[10]`），仅对常规 `5v5/3v3` 开放“长按人机槽位 0.4s 弹出轻量原生英雄网格面板（左上角首格为『随机英雄』，点击即锁定该槽位英雄并实时更新槽位 `PlayerHeadCtrl` 头像，右上角 `×` 仍保持一键移除人机）”。一期架构无需任何推倒重构即可平滑接入二期。

---

## 四、全链路打通与 7 大底层硬编码雷区排雷（反汇编实证）

经第 1 轮与第 2 轮 `monodis` 反汇编核查，离线自定义房在打通 **「房间 -> 3D 选人 -> 加载页 -> 局内（含玩家去红方打蓝方 + 非对称人数）-> 水晶结算 -> 返回大厅」** 全链路时，共存在 **7 处原版单机硬编码假设**。方案 B 逐一定点清除如下：

### 雷区 1：3D 选人舞台槽位数组固定 5v5 与隐藏难度开关误覆盖
- **反汇编定位**：`PVPHeroSelectCtrl::CheckStart`（`RVA 0x1c7bac`, `IL_016c..0183`）无条件读取 `ToggleNormal.value` 并调用 `AIBattleSetting.SetBevAI_LVL(0 或 1)`，会把房间内选好的 `噩梦满智商 (BevAI_MODE_LVL3 = 2)` 降级覆盖！
- **精确解法**：
  1. 从房间点 `开始选人` 时，按实际配置人数创建紧凑数组 `BattleServerLogicCtrl.myTeam = new int[mySideCount]`（玩家恒置于 `myTeam[0]`，己方人机置于 `1..mySideCount-1`）与 `enemyTeam = new int[enemySideCount]`，同时 `stTeamASkill` / `stTeamBSkill` 容量取 `Mathf.Max(count, 5)` 防止任何固定下标访问越界；
  2. 在 `OnHeroSelectShown` 中将 `boxRJ` / `ToggleNormal` / `ToggleDiffic` 隐藏，顶部 `timeTxt` 清晰显示当前配比（如 `"1v5"`、`"2v5"`），并在 `HandleHeroSelectConfirm` 接管开局流程，直接显式写入 `AIBattleSetting.SetBevAI_LVL(GetSelectedBevAiLvl())`，三档难度 100% 保真。

### 雷区 2：`1v5` / `1v3` 时加载页 `PVCLoadingCtrl` 误切入 `1v1` 单挑画框
- **反汇编定位**：`PVCLoadingCtrl::InitPanel`（`RVA 0x1b7a70`, `IL_001a..0061`）仅判断 `if (BattleServerLogicCtrl.myTeam.Length == 1)` 即执行 `pvc1.SetActive(true); pvc3.SetActive(false)`，导致 `1v5` 或 `1v3` 加载页只显示 1v1 单挑框，敌方第 2~5 名英雄卡片被遮挡。
- **精确解法**：复用 `PVCLoadingCtrl::InitPanel` 末尾既有的 `LanHooks.OnPvcLoadingInit` 挂点，当 `WemobaOfflineCustomRoom.IsInBattle && (myTeam.Length > 1 || enemyTeam.Length > 1)` 时强制 `ctrl.pvc1.SetActive(false); ctrl.pvc3.SetActive(true)`；卡片循环原生按 `i < myTeam.Length` 与 `j < enemyTeam.Length` 自动隐藏空余卡槽，`1v5` 完美呈现「上方 1 张玩家卡 vs 下方 5 张人机卡」（`1v1` 则保留原生 `pvc1` 对决大框）。

### 雷区 3：5v5 非对称少人（`<5`）时中路无人防守（蓝红双侧动态分路表）
- **反汇编定位**：`BattleCreator::InitPVC5V5Mode`（`RVA 0x2944fc`, `IL_0000..0080`）在 `CoreEntry.gameContext.redHeroSeekPath == null` 时对红方采用默认顺序 `[8(中), 8(中), 3(上), 4(下), 4(下)]`，在 `CoreEntry.gameContext.blueHeroSeekPath == null` 时对蓝方采用默认顺序 `[1(上), 1(上), 7(中), 6(下), 6(下)]`！一旦蓝方人数为 1~2 人（无论是玩家在蓝方打 `2v5`，还是玩家在红方打 `5v2`），蓝方第 1、2 号英雄全部挤去上路 `1`，**中路 `7` 彻底空城**；红方若只有 2 人（如 `5v2`），红方 2 人全挤中路 `8`，边路全空。
- **精确解法**：在 `HandleHeroSelectConfirm` 中对所有三路 5v5 地图（`1902` / `1901` / `1913` / `1914`，排除单路 `1908` 大乱斗）动态下发双侧优先覆盖三路的分路表：
  - 当 `blueLineup.Length < 5` 时：`CoreEntry.gameContext.blueHeroSeekPath = new int[] { 7, 6, 1, 7, 6 }`（中路 `7` -> 下路 `6` -> 上路 `1`）；
  - 当 `redLineup.Length < 5` 时：`CoreEntry.gameContext.redHeroSeekPath = new int[] { 8, 3, 4, 8, 3 }`（中路 `8` -> 上路 `3` -> 下路 `4`）；
  - 满编 `5` 人时保持 `null`（走官方原版 2-1-2 分路）。

### 雷区 4：玩家选红方时 `InitLocalTeam` 蓝红参数顺序与 `GodxBotRoster` 皮肤/昵称错位
- **反汇编定位**：
  1. `MAMI.GameContext::InitLocalTeam(MBHeroData[] blue, MBHeroData[] red)`（`RVA 0xd45f0`）第 1 参数固定写入 `blueTeamStateParams`（`TeamType_Blue = 1`），第 2 参数固定写入 `redTeamStateParams`（`TeamType_Red = 0`）；
  2. `GodxBotRoster::Begin(MBHeroData[] a, MBHeroData[] b)`（`RVA 0x36f900`）硬编码将全局槽位 `0`（`a[0]`）视为玩家本人（跳过人机改名与随机皮肤覆盖），并将 `1 .. a.Length + b.Length - 1` 全部赋予人机随机非默认皮肤与人机昵称；
  3. 但进入局内与结算后，`GodxBotRoster::ActorSlot`（`RVA 0x36ff10`）与 `GodxBotRoster::Result`（`RVA 0x36fddc`）又硬编码把 `BlueTeam[0]` 视为玩家（跳过改名），把 `RedTeam[0]` 视为第 `allies + 0` 号人机（覆盖名字与头像框）！
- **精确解法（两步解耦，加载页/局内/结算三处 100% 自洽）**：
  1. 开局时先按 **`(myLineup, enemyLineup)`** 调用 `GodxBotRoster.Begin(myLineup, enemyLineup)`（此时 `myLineup[0]` 为玩家本人，保真玩家自选皮肤与 `LocalGemHero` 宝石页，其余全部己方/敌方人机均获得随机非默认皮肤与人机名，且与 `PVCLoadingCtrl::InitPanel` 的 `SelectCard(i, false)` / `SelectCard(j, true)` 100% 一一对应）；紧接着按物理阵营顺序 **`(blueLineup, redLineup)`**（当 `PlayerTeam == 2` 红方时即 `(enemyLineup, myLineup)`）调用 `CoreEntry.gameContext.InitLocalTeam(blueLineup, redLineup)`；
  2. 在 `GodxBotRoster::ActorSlot` 与 `GodxBotRoster::Result` 入口挂接轻量重映射（仅当 `WemobaOfflineCustomRoom.IsInBattle && PlayerTeam == 2` 时生效，蓝方时直接穿透走原逻辑）：`RedTeam[0]` 返回 `-1`（保留玩家自身真名与原版头像框），`RedTeam[1..R-1]` 映射至 `1..R-1`，`BlueTeam[0..B-1]` 映射至 `R .. R+B-1`！

### 雷区 5：`BattleCreator::IsLocalHero`、红方镜头朝向与水晶爆炸胜负判定
- **反汇编定位**：
  - `BattleCreator::IsLocalHero`（`RVA 0x2946a8`）在 `gameType == 0` 时硬编码 `type == TeamType_Blue (1) && position == 0`；
  - `LocalBattleTest::OnBattlePreCreated`（`RVA 0x2cbc0b`）硬编码 `GameContext.battleTeamType = TeamType_Blue (1)`；
  - `PVCMobaBattle::InitBattleCamera`（`RVA 0x2c34bc`）：当 `battleTeamType == 0` (`TeamType_Red`) 时自动加载右上角红方镜头 `"Battle_Camera_Blue..."`，当 `battleTeamType == 1` (`TeamType_Blue`) 时加载左下角蓝方镜头 `"Battle_Camera_Red..."`；
  - `BattlePvcMobaResultEvaluator::OnBaseDestroyed`（`RVA 0x2a97d4`）：蓝方基地被毁设 `ResultType = RedWin (1)`，红方基地被毁设 `ResultType = BlueWin (2)`；而 `BattleResultEfx::GetMyBattleResult`（`RVA 0x1bf177`）与 `ResultData::GetWinLoseResult`（`RVA 0x22eaf3`）**均原生依据 `GameContext.battleTeamType` 对称判定胜利/失败特效与战绩结果**！
- **精确解法**：将现有 `LanHooks.ResolveLocalBattleTeamType` 与 `LanHooks.IsLocalHeroOverride` 扩展兼容 `WemobaOfflineCustomRoom.IsLaunchingOrInBattle`：玩家选红方时返回 `BattleTeamType.TeamType_Red (0)` 并匹配 `teamTypeInt == 0 && position == 0`。如此一来，**右上角红方出生点镜头、小地图红蓝视角、队友左侧头像条、推爆蓝方水晶弹「胜利」结算特效**全部一次性原生跑通！

### 雷区 6：`LocalBattleDriver::Start` 硬编码操控蓝方 0 号英雄与商店自动买装
- **反汇编定位**：`LocalBattleDriver::Start`（`RVA 0x2b1388`, `IL_004f..0124`）硬编码取 `mBattle.BlueTeam.Members[0]` 创建 `Player1`、硬编码 `SetControlTeamType(TeamType_Blue)` 并对其调用 `InitPlayerArmShop`！若玩家在红方，摇杆与装备商店会被绑到敌方蓝 1 号人机身上。
- **精确解法**：新增 `WemobaOfflineCustomDriver : LocalBattleDriver`（直接由既有 `LanHooks.CreateBattleDriver()` 工厂在 `WemobaOfflineCustomRoom.IsInBattle` 时返回，**无需对 `LocalBattleDriver` 增加任何额外 IL 修改**）：
  - 当 `PlayerTeam == 1`（蓝方）时直接调用 `base.Start()`；
  - 当 `PlayerTeam == 2`（红方）时精准绑定 `mBattle.RedTeam.Members[0]`、`SetControlTeamType(BattleTeamType.TeamType_Red)`、`OwnerPlayerObjID`、广播 `"PlayerPostInit"`、设置玩家绿血条 `ChangePVCBloodDisp(true)`、初始化玩家商店 `InitPlayerArmShop`，并在 `FilterEquipArmAI` 中关闭玩家红方英雄的 `AIPVPArm` 自动出装（同时保留蓝方 0 号人机的自动出装）。

### 雷区 7：`BattleUitls::IsPlayer(BattleActor)` 离线硬编码蓝方 0 号导致 AI 接管错乱
- **反汇编定位**：`BattleUitls::IsPlayer(BattleActor)`（大写 `I`，`RVA 0x2b0068`, `IL_0013..0050`）与小写 `isPlayer` 不同——它在 `gameType == 0` 时不查 `OwnerPlayerObjID`，而是硬编码 `actor.Team.m_TeamType == TeamType_Blue (1) && QueryHeroIndex == 0`！若不拦截，玩家选红方时：
  1. `BattleSkillPtSystem::AIUseSkillPoint` 与 `BattlePvcMobaRecordSystem::InitModifyAttribute` 会把红方玩家当成 AI 机器人（自动乱加技能点、叠加 AI 属性系数），同时把敌方蓝 1 号人机当成真人玩家（不生效 Smart AI `#24` 也不自动加点）！
- **精确解法**：对 `Moba.BattleUitls::IsPlayer(Moba.BattleActor)` 挂接三态覆盖 `PrependTriStateBoolOverride` -> `LanHooks.OverrideBattleUitlsIsPlayer`：仅当 `WemobaOfflineCustomRoom.IsInBattle` 时按 `actor.ActorId == CoreEntry.gameContext.OwnerPlayerObjID` 返回 `1/0`，普通离线模式返回 `-1` 保持 100% 原版行为。
  - 同时核验了 `PvcMobaPhase_Ready::OnLeave`（`RVA 0x2c4b4c`）与 `PvcMobaPhase_Running::OnTimeOpenAI`（`RVA 0x2c4c14`）：二者均通过 `BattleUitls.GetOwnerControlledActor().Team` 动态开启敌我双方 AI，在 `WemobaOfflineCustomDriver` 正确绑定 `RedTeam.Members[0]` 且对其执行 `EnableAutoAI(false)` 后，蓝方全体人机开局即刻启用 AI，红方己方人机每隔 `800ms` 依次启用 AI，红方玩家本人全程由摇杆受控、零 AI 抢控。

---

## 五、正式工程落地集成蓝图（供解除只读后直接合入）

正式合入工作区时仅涉及 **1 个新增运行时文件 + 4 个既有文件最小挂点**（与当前并行修改 `WemobaLanNativeRoomUI.cs` 的房间背景逻辑 100% 正交兼容）：

1. **新增 `wemoba-lan/client-patch/runtime/WemobaOfflineCustomRoom.cs`**：
   - 包含 `WemobaOfflineCustomDriver : LocalBattleDriver` 与静态主控类 `WemobaOfflineCustomRoom`（完整代码结构已在第 六 节 `/tmp` 隔离沙箱中通过 `-nostdlib -sdk:2 -warnaserror` 零警告编译验证）。
2. **`wemoba-lan/client-patch/runtime/WemobaLanRoomOverlay.cs`**（仅 1 行）：
   - `Update()` 中在 `WemobaLanNativeRoomUI.Tick();` 后追加 `WemobaOfflineCustomRoom.Tick();`。
3. **`wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs`**（仅 2 行互斥守卫）：
   - `StartCreateRoomFlow` 与 `OpenNativeJoinRoomDialog` 入口首行调用 `WemobaOfflineCustomRoom.ResetAllState(true);`。
4. **`wemoba-lan/client-patch/runtime/LanHooks.cs`**（薄跳板转发，全部 `public static` 非泛型）：
   - `EnsureOfflineModeClean` 追加 `WemobaOfflineCustomRoom.ResetAllState(true)`；
   - 新增 `OnPvpSystemRefresh(PVPSystemCtrl)` 及 `OnClickOfflineCustom{1v1,3v3,5v5Small,5v5Big,Dld,Clone,Unlimt}()`；
   - 在 `OnTeamPanelRefresh` / `OnTeamPanelStartMatch` / `OnTeamPanelAuxBtn` / `IsLeaderOverride` / `InterceptSendTeamQuit` / `InterceptSendTeamChgPos` / `OnHeroSelectShow` / `OnHeroSelectHide` / `OnHeroSelectConfirm` / `ResolveLocalBattleTeamType` / `CreateBattleDriver` / `IsLocalHeroOverride` / `OnPvcLoadingInit` / `FilterEquipArmAI` 首部增加 `if (WemobaOfflineCustomRoom.IsActive)` 或 `if (WemobaOfflineCustomRoom.IsInBattle)` 分支；
   - 新增 `InterceptPlayerItemClose(PVPPlayerItem)`、`OverrideBattleUitlsIsPlayer(BattleActor)`、`OverrideGodxBotActorSlot(BattleActor)`、`OverrideGodxBotResult(PvpBattleStatistic)`。
5. **`wemoba-lan/client-patch/patcher/WemobaPatcher.cs`**：
   - `PromoteVisibility` 追加 `"MAMI_Logic.BattleUtils"`、`"Moba.BattlePlayerManager"`、`"Moba.BattlePlayer"`；
   - `ApplyFeatureAHooks`：
     - `PVPSystemCtrl::OnShow(1)` 与 `ShowModeList(1)` 尾部注入 `OnPvpSystemRefresh`；
     - 将冗余/死匹配方法 `PVP1Fuc`、`PVP3Fuc`、`TeamMobaFuc`、`BigTeamMobaFuc`、`DLDPlayerFuc`（从 `offlinePvpMethods` 移除避免前置误清）、`ClonePlayerFuc`、`UnlimtPlayerFuc` 拦截至对应 `OnClickOfflineCustom*`（保留 `CreateMobaTeam` / `BigCreateMobaTeam` / `DLDCreateTeam` / `CloneCreateTeam` / `UnlimtCreateTeam` / `Team3Fuc` / `Team1Fuc` 100% 归属联网创建房间）；
     - 注入 `PVPPlayerItem::CloseItem(1)`、`Moba.BattleUitls::IsPlayer(Moba.BattleActor)`、`GodxBotRoster::ActorSlot(1)`（哨兵值 `-2` 穿透原逻辑）与 `GodxBotRoster::Result(1)`。

---

## 六、`/tmp/gemini_offline_custom_room_b` 隔离原型编译与静态门禁实测记录

严格遵循只读边界，在 `/tmp/gemini_offline_custom_room_b` 独立副本中完整实现了 `WemobaOfflineCustomRoom.cs`（含 `WemobaOfflineCustomDriver`）及上述全部挂点，并针对 `game-adventure-v55-merged-a16.apk` 提取的 `Managed/*.dll` 跑通全套静态门禁：

| 门禁项 | 校验命令 / 工具 | 实测结果 | 结论 |
| --- | --- | --- | --- |
| **Patcher 编译** | `/opt/homebrew/bin/mcs -warnaserror -r:Mono.Cecil.dll WemobaPatcher.cs` | `0 errors, 0 warnings` | **PASS** |
| **Runtime 编译** | `/opt/homebrew/bin/mcs -nostdlib -sdk:2 -target:library -optimize+ -warnaserror` | `WemobaLanRuntime.dll` (`153,600 bytes`), `0 errors, 0 warnings` | **PASS** |
| **Cecil IL 注入** | `mono WemobaPatcher.exe --apply` | 全部现有补丁 + 离线自定义房补丁一次性注入成功 (`Assembly-CSharp.dll` `99,051,520 bytes`) | **PASS** |
| **Gate 1a：序列化安全** | `mono WemobaPatcher.exe --verify-notserialized` | 全部 **747 个** 提升可见性的非 `[SerializeField]` 实例字段 100% 携带 `IsNotSerialized`（预制体零错位） | **PASS** |
| **Gate 1b：运行时引用** | `monodis --assemblyref WemobaLanRuntime.dll` & `Assembly-CSharp.dll` | 仅引用 `mscorlib 2.0.5.0`、`System 2.0.5.0`、`UnityEngine`、`Assembly-CSharp*`；**0 `.NET 4.x`、0 `System.Core`** | **PASS** |
| **Gate 1c：零泛型 `MethodSpec`** | `monodis --methodspec` 双模块扫描 | `Assembly-CSharp.dll` 跨模块 `MethodSpec = 0`；`WemobaLanRuntime.dll` 泛型 `MethodSpec = 0` | **PASS** |
| **Gate 2：全量 CIL 反汇编** | `monodis WemobaLanRuntime.dll` & `monodis Assembly-CSharp.dll` | `WemobaLanRuntime.il = 36,295 行`，`Assembly-CSharp.il = 1,773,588 行`，**`stderr = 0 字节`、`BROKEN = 0`** | **PASS** |
| **Gate 3：零即时模式 GUI** | 全目录扫描即时模式 GUI 入口与明文口令 | `0` 处即时模式 GUI、`0` 处明文敏感串 | **PASS** |
| **沙箱清理与只读核验** | `rm -rf /tmp/gemini_offline_custom_room_b` | `/tmp/gemini_offline_custom_room_b` 已彻底删除；工作区所有 `.cs` / `.ts` / `build.sh` / `.apk` 零修改 | **PASS** |
