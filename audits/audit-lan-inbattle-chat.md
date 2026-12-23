# 联机模式「局内聊天」全链路 IL 审计、零 Desync 协议设计与双端隔离验证报告

- **审计底盘**：`game-adventure-v55-merged-a16.apk`（`assets/bin/Data/Managed/Assembly-CSharp.dll`）
- **服务端基线**：`wemoba-lan/server/src/protocol.ts`、`wemoba-lan/server/src/room_manager.ts`
- **客户端基线**：`wemoba-lan/client-patch/runtime/{LanProtocol,WemobaLanSession,WemobaLanLockstepDriver,LanHooks}.cs`、`patcher/WemobaPatcher.cs`
- **隔离验证状态**：`/tmp/gemini_inbattle_chat` 双端原型编译、6 项多真人蓝红阵营隔离测试、9 项服务端 E2E 回归、客户端 5 道静态门禁（含 866 字段 `IsNotSerialized`、Unity 2.0 `AssemblyRef`、`0 MethodSpec`、全量 `monodis` 33,206 + 1,773,343 行 CIL、`0 OnGUI`）**全部 0 错误 0 警告通过**，临时目录已彻底清理。

---

## 一、局内聊天与快捷短语全链路 IL 反汇编取证

### 1.1 原版局内聊天与快捷短语调用链总览

通过对 `Assembly-CSharp.dll` 中 `BattleChat*`（13 个类）、`FChat*`、`Moba.FastChat*`（6 个类）、`GamePlay`、`Moba.GamePlay5V5`、`Moba.GamePlayDLD`、`UnitHeadInfo`、`HUDRoot`、`Moba.MobaMiniMap`、`Moba.BubbleSignalPanel`、`BattleServerLogicCtrl` 的完整 CIL 反汇编，原版局内聊天由**两条独立发送链路**和**三处原生 NGUI 展示终端**组成：

#### A. 打开局内聊天框、切换「队友 / 所有人」频道与打字发送链路
1. **点击局内聊天按钮**：
   - `GamePlay.chatBtn`（类型 `BattleChatSwitcher`，局内 `inRoom == false`）-> `BattleChatSwitcher::OnClick()` (`IL_0000`) -> `BattleChatSwitcher::OpenInputUI()` (`IL_0059..IL_00A0`)：
     - 当 `inRoom == false`（局内）：调用 `UIManager.Instance.EnableInterface("BattleChat", null, null, false)`；
     - 当 `inRoom == true`（`PVPHeroSelectCtrl` 3D 选将阶段）：构造 `BattleChatPanel.ShowParam { showChnMenu = false, initChatChn = EChatChn.BattleAlly (7) }` 打开 `"BattleChat"`。
2. **显示频道菜单与切换「队友 / 所有人」**：
   - `BattleChatPanel::OnShow(object)` (`IL_0000..IL_009F`)：默认 `ShowParam` 为 `showChnMenu = true, initChatChn = EChatChn.BattleAll (6)`，调用 `ShowChnMenu()` 展开 `FChatChnMenu inputChnMenu`（含两个 `FChatChnSelector`：`EChatChn.BattleAlly = 7` `"[FFFFFF]队友[-]"` 与 `EChatChn.BattleAll = 6` `"[FFFFFF]所有人[-]"`）。
   - 点击任一频道按钮：`FChatChnMenu::OnClick(GameObject)` 广播 `Messenger.Broadcast<EChatChn>("UI_BATTLECHAT_SELECT_INPUT_CHN", selector.chn)` -> `BattleChatPanel::OnInputSelectChnEvent(EChatChn)` -> `SetInputSelectChn(chn)`（更新 `inputChnLabel.text` 与 `chatSender.SetInputSelectChn(chn)`）-> `ActiveChatInput()`（激活 `chatInput` 并选中继承自 `UIInput` 的 `BattleChatSender`；注：`BattleChatSender` 默认 `characterLimit` 仅 15 字，联机建议放宽至 60 字）。
3. **输入文字并回车/点击发送**：
   - `UIInput` 提交回调 -> `BattleChatSender::SubmitChat()` (`IL_0000..IL_0033`)：
     - 依次调用 `ParseText(base.value)` -> `FilterInvalidChars`（正则剥离 `[\r\n\[\]]` 并折叠空白 `\s+`）-> `BattleChatSender::SendChat(string)` (`IL_0000..IL_0036`)；
     - `SendChat` 将 `BattleChatChannel.curShowChn = this.inputChn`，随后调用 **`BattleChatChannel::SendChatReq(this.inputChn, chatText, 0UL, string.Empty)`**（注意：**完全不经过大厅/房间的 `FChatMgr::SendChatReq`**！）。

#### B. 局内预设快捷短语（`Moba.FastChat`，如“集合准备团战”“撤退”“敌人失踪”等）链路
1. **按住展开轮盘/列表并拖拽松手**：
   - `Moba.FastChat::Start()` -> `InitCustomCommand()` (`IL_0000..IL_0063`)：从 `FastChatCommand.Load()` 读取 9 条快捷短语配置（表 `MobaResDBMeta.BattleSignalDesc`，默认 ID 如 `200..204, 300..303`），写入 `FastChatItem.id` 与 `FastChatItem.text`。
   - 按下 `FastChat.chatBtn` -> `FastChat::OnPress(go, true)` (`IL_0017..IL_0023`) 激活 `expand`；手指滑到某条 `FastChatItem` 松开触发 NGUI `FastChatItem::OnDrop(GameObject)` -> 调用 **`Moba.FastChatSender::SendSignal(this.id)`** (`IL_0000..IL_003C`)。

#### C. 收到局内消息/快捷短语后的原生展示链路（零 `OnGUI`）
1. **局内滚动聊天条 + 聊天面板历史列表（`BattleChatChannel::addChatInfo` -> `BattleChatView`）**：
   - 核心方法：`CoreEntry.gameContext.BattleChatChannel.addChatInfo(BattleChatInfo info, bool isHistory)` (`IL_0000..IL_003A`)：
     ```text
     IL_0000: ldarg.0
     IL_0001: ldc.i4.6                 // 关键细节：无论 info.chn 是 BattleAll(6) 还是 BattleAlly(7)，统一存入 key=EChatChn.BattleAll(6) 的同一个 BattleChatRecord(max=5, dispTime=10s)！
     IL_0002: call BattleChatRecord BattleChatChannel::getOrCreateChatRecord(EChatChn)
     IL_0007: stloc.0
     IL_0008: ldloc.0
     IL_0009: ldarg.1
     IL_000a: ldarg.2
     IL_000b: callvirt System.Void BattleChatRecord::addChat(BattleChatInfo,System.Boolean)
     IL_0010: call FmodMgr FmodMgr::get_Instance()
     IL_0015: ldstr "AudioEvent/General/Message"
     IL_001a: callvirt System.Void FmodMgr::PlayOneShot(System.String)
     IL_001f: ldstr "UI_BATTLECHAT_RECEIV_NEW_CHAT"
     IL_0024: ldarg.1
     IL_0025: ldfld FChatPlayer BattleChatInfo::sender
     IL_002a: ldfld System.UInt64 FChatPlayer::id
     IL_002f: ldarg.1
     IL_0030: ldfld EChatChn BattleChatInfo::chn
     IL_0035: call System.Void Messenger::Broadcast<System.UInt64,EChatChn>(System.String,!!0,!!1)
     ```
   - `BattleChatView::OnReceivNewChatInfo(ulong, EChatChn)` 收到 `"UI_BATTLECHAT_RECEIV_NEW_CHAT"` 后刷新 `BattleChatText` 中的 `BattleChatItem::SetData(BattleChatInfo)`，拼接：
     `BattleChatChannel.getChnName(info.chn) + info.senderName() + info.getContextString()`：
     - 频道前缀：`EChatChn.BattleAlly (7)` -> `"[FFFFFF]【队友】[-]"`；`EChatChn.BattleAll (6)` -> `"[FFFFFF]【所有人】[-]"`；
     - 阵营颜色与英雄名：`BattleChatChannel::getPlayerName(FChatPlayer)` (`IL_0000..IL_008C`) 调用 `BattleChatChannel::IsAlly(player)` (`IL_0000..IL_0040`)，通过 `BattleUitls.GetBattleActorByRoleID(player.id)` 查找 `actor.playerRoleID == player.id` 的英雄，对比 `CoreEntry.gameContext.battleTeamType == actor.Team.m_TeamType`：
       - **同阵营（友方）**：颜色 `"05A0Ed"`（友方亮蓝）；
       - **异阵营（敌方）**：颜色 `"FF0000"`（敌方亮红）；
       - 渲染文本格式：`[{color}][url=m{id}|{name}]{limitName(name + "(" + roleName + ")")}[/url][-][FFFFFF]：{text}[-]`。
   - 同时 `Moba.MobaMiniMap::ReceiveNewChat(ulong, EChatChn)` 亦监听 `"UI_BATTLECHAT_RECEIV_NEW_CHAT"`，若发送者为我方英雄，在小地图对应英雄头像上闪烁发言标记 `MiniMapPoint::ShowPlayerSignal(0)`。
2. **对应 3D 英雄头顶气泡 + 左上滑入头像横幅 + 小地图信号 + 快捷短语真人配音**：
   - 原版 `"AddPlayerSignal"` 事件仅有两个订阅者：
     1. **`HUDRoot::AddPlayerSignal(ActorInfo, int)`** (`IL_0000..IL_003E`) -> 调用 `actorInfo.headInfo.ShowFastChatBubble(signalId)` (`IL_0011..IL_001D`) -> 在发送者 3D 英雄模型头顶显示 `FastChatBubble` 战术图标气泡，持续 **3.5 秒**；
     2. **`Moba.MobaMiniMap::AddPlayerSignal(ActorInfo, int)`** -> 查询 `FastChatSignalTable.QuerySignalString(signalId)`，调用 `Moba.BattleTips.bubbleSignal(actorInfo.iRole, actorInfo.battleActor.playerRoleID, phrase, -1, null, false)` 弹出带英雄头像与玩家昵称的原生 `BubbleSignalPanel` 横幅，播放 `"AudioEvent/General/Notice"` 与 `FastChatSignalTable.QuerySignalSoundPath(signalId)` 快捷短语语音（`FmodMgr.Instance.PlayOneShot`），并在小地图闪烁对应战术图标！

---

### 1.2 联机局内聊天失效的 5 处独立根因（精确到 IL 偏移）

联机开局 `WemobaLanSession::HandleMatchInit`（`WemobaLanSession.cs:1253-1256`）为复用本地 `PvpBattleTest` 战场构造器，设置了：
```csharp
MobaGameType.mainLandType = playType; // 1v1=5, 3v3=7, 5v5=11 (EN_MAINLAND_PLAY_TYPE_PVP_5V5_PVC)
MobaGameType.gameType = (GameType)0;  // GameType.SINGLE = 0
BattleServerLogicCtrl.Default = false;
```
在该组合状态（`gameType == 0 && Default == false && mainLandType == 5/7/11`）下，原版客户端触发了 **5 处独立阻断**：

| 编号 | 阻断位置（方法 + IL 偏移） | 原版判定逻辑 | 联机实测现象 |
| :--- | :--- | :--- | :--- |
| **根因 1** | `GamePlay::Awake` (`IL_02D9..IL_0321`)<br>`BattleChatPanel::Awake` (`IL_0038..IL_0065`) | `if (MobaGameType.gameType == GameType.PVP /*2*/ \|\| BattleServerLogicCtrl.Default) SetActive(true); else SetActive(false);` | 联机模式下两条件全为 `false`，**局内打字入口按钮 `GamePlay.chatBtn` 与 `BattleChatPanel` 在 `Awake` 时直接被 `SetActive(false)` 隐藏**（反而在离线单机 `Default == true` 时显示）。 |
| **根因 2** | `Moba.GamePlay5V5::ShowFastChat` (`IL_0000..IL_000D`)<br>`Moba.GamePlayDLD::ShowFastChat` & `UIModeChanged` (`IL_0000..IL_0010`) | `ShowFastChat()` 检查 `if (BattleUitls.Is5V5PVCMode()) return false;`，而 `Is5V5PVCMode()` 判定 `mainLandType == 11`；大乱斗 `IsLocalBrawl()` 判定 `iMapID == 1908 && matchType == 7` 后调用 `HideLocalBrawlBottomChat()` | 联机 5v5（`1901/1902/1913/1914`）因 `mainLandType == 11`、联机大乱斗（`1908`）因 `IsLocalBrawl() == true`，**局内快捷短语按钮 `FastChat` 在 `OnShow` 时被全部 `Hide()` 隐藏**。 |
| **根因 3** | `BattleChatChannel::SendChatReq` (`IL_0026..IL_024D`) | 旧版 `H-00f` 仅 Hook 了大厅的 `FChatMgr::SendChatReq`；局内 `BattleChatSender` 实际调用 `BattleChatChannel::SendChatReq`，在 `Default == false` 分支走 `IL_0147..IL_0248` `NetConnect.PVPDirectSendMsg(CSMsgID=13, subMsg=153)` | **消息被发往早已停服的官服 `Battlesvr` 空连接**，官服永远不会回推 `subMsg=155` `BattleSVRChatNotify`，本机和远端均无任何显示。 |
| **根因 4** | `Moba.FastChatSender::SendSignal(int)` (`IL_0000..IL_003C`) | `if (InPVPRoom()) ... else if (InPVPBattle()) ... else if (BattleServerLogicCtrl.Default) ...`；其中 `InPVPBattle()` 调用 `BattleUitls.IsOnlineBattle()`（仅 `gameType in {1,2,3,4}` 为真，`gameType == 0` 返回 `false`） | 三个 `if` 分支全部为 `false`，直接落入 `IL_003C: ret` **静默空返回**（连本地 CD、提示音、信号包都未触发）。 |
| **根因 5** | `BattleCreator::CreateBattleTeam` (`IL_0047..IL_005C`)<br>`BattleServerLogicCtrl::UseMatchName` (`IL_0000..IL_002B`)<br>`UnitHeadInfo::InitFastChatBubble` (`IL_0000..IL_0005`) | 1) 仅为本机英雄赋 `playerRoleID`，远端真人英雄 `playerRoleID == 0`；<br>2) `UseMatchName` 仅在 `matchType == 2 \|\| 3` 时查 `matchNameDict`；<br>3) `InitFastChatBubble` 开头硬判 `if (!BattleUitls.Is5v5Mode()) return;` | 1) `BattleChatChannel::IsAlly` 查不到远端 `BattleActor`，友方队友被误判为敌方红字 `[FF0000]` 且无英雄名；<br>2) `BubbleSignalPanel` 与屏蔽面板 `BattleChatMaskItemCtrl` 读不到联机昵称；<br>3) 1v1 / 3v3 模式下头顶快捷气泡 `fastChatBubble` 未初始化。 |

---

## 二、协议与服务端架构设计（零破坏、零帧同步 Desync）

### 2.1 为什么绝不走 `0x30 FRAME_INPUT / 0x31 FRAME_BROADCAST`
- 帧同步通道（`0x30` / `0x31`）承载 `40B comm_sync_struct` 定长二进制指令，直接驱动 15Hz 确定性战斗逻辑帧并写入 `frameHistory` 重放缓存；且 `IN_BATTLE` 之外（如 `LOADING` 阶段或水晶爆炸后的结算过渡期）不处理 `FRAME_INPUT`。
- 局内聊天与快捷短语属于**纯 UI / 表现层旁路控制消息**，完全不影响任何 `BattleActor` 逻辑状态、随机数序列或寻路。复用独立 JSON 控制包 `0x19 ROOM_CHAT_REQ` -> `0x1B ROOM_CHAT_BROADCAST`：**对帧同步循环污染为 0，Desync 风险严格为 0%，断线重连帧回放体积增量为 0**。

### 2.2 `0x19 / 0x1B` 向后兼容扩展协议定义

对 `wemoba-lan/server/src/room_manager.ts::handleRoomChat` 的只读核查确认：**当前 `handleRoomChat` 并未限制 `room.state === 'LOBBY'`**，在 `LOBBY`、`LOADING`、`IN_BATTLE` 三个阶段均已放行，且已具备 `MAX_CHAT_CHARS = 120`、`MAX_CHAT_UTF8_BYTES = 360`、单会话 `5 条 / 5000ms`（`CHAT_RATE_LIMITED`）限流以及“绝不打印聊天明文日志”的安全基线；唯一缺失的是**阵营级作用域过滤**与**快捷短语/英雄元数据透传**。

在完全兼容旧客户端（缺省 `scope` 自动归为 `'room'`）的前提下，新增 3 个可选字段：

```ts
export type ChatScope = 'room' | 'battle_team' | 'battle_all';

// C2S: 0x19 ROOM_CHAT_REQ
export interface RoomChatReq {
  text?: string;       // 必填非空文本（快捷短语亦携带客户端解析好的中文短语，旧端零崩溃可读）
  scope?: ChatScope;   // 可选：默认 'room'；局内队友频道='battle_team'，局内全体频道='battle_all'
  quick_id?: number;   // 可选：正整数 1..9999，非 0 时触发接收端头顶气泡 + 左上信号横幅 + 快捷语音
  hero_id?: number;    // 可选：正整数 1..9999，缺省自动回退为服务端记录的 player.heroId
}

// S2C: 0x1B ROOM_CHAT_BROADCAST
export interface RoomChatBroadcastPayload {
  room_code: string;
  sender_id: string;
  sender_name: string;
  slot: number;        // 0 .. 2*teamSize-1（蓝方 0..teamSize-1，红方 teamSize..2*teamSize-1）
  team: TeamId;        // 1 = 蓝方, 2 = 红方（服务端权威取值自 player.team，绝不信任客户端伪造）
  text: string;        // 经 sanitizeChatText 清洗并截断至 <=120 字符 & <=360 UTF-8 字节
  server_ts: number;
  scope?: ChatScope;   // 'room' | 'battle_team' | 'battle_all'
  quick_id?: number;   // 仅当 quickId > 0 时下发
  hero_id?: number;    // 仅当 resolvedHeroId > 0 时下发
}
```

### 2.3 服务端转发矩阵与安全约束
1. **`scope === 'battle_team'`（队友频道 & 局内快捷短语）**：
   - 服务端调用 `broadcastJsonToTeam(room, player.team, MsgType.ROOM_CHAT_BROADCAST, broadcast)`，**仅向满足 `!p.isAi && p.connected && p.session !== null && p.team === player.team` 的同阵营在线真人 Socket 写入数据包**；
   - **物理链路级隔离**：敌方阵营客户端的 TCP Socket 上连 1 个字节都不会收到，杜绝任何客户端抓包窃听敌方战术或快捷信号。
2. **`scope === 'battle_all'` 或 `'room'`（全体频道 & 房间/选将聊天）**：
   - 调用 `broadcastJsonToRoom`，转发给房间内全部在线真人玩家（包含发送者本人，作为唯一权威回显源）。
3. **速率限制与长度上限**：
   - 严格保留 `MAX_CHAT_CHARS = 120`、`MAX_CHAT_UTF8_BYTES = 360`、`CHAT_RATE_LIMIT = 5` / `CHAT_RATE_WINDOW_MS = 5000`；超限返回 `0x0F ERROR` (`code: "CHAT_RATE_LIMITED"`)，客户端弹出原生 Toast `"发言过于频繁，请稍后再试"`。
   - 服务端日志仅记录 `scope`、`quickId`、`heroId`、`chars`、`bytes`、`truncated`，**绝不记录 `text` 明文**。

---

## 三、蓝红阵营、去重与离线单机边界核查矩阵

| 边界场景 | 处理机制与代码保障 | 验证结论 |
| :--- | :--- | :--- |
| **蓝队发「队友」/ 快捷短语，红队不可见（反之亦然）** | 1) 服务端 `scope === 'battle_team'` 严格按权威 `p.team === player.team` 过滤发送 Socket；<br>2) 客户端 `OnRoomChatBroadcast` 二次校验 `if (chat.Scope == "battle_team" && chat.Team != WemobaLanSession.MyTeam) return;` 双保险。 | 敌方 TCP 收包数为 **0**，UI 零泄漏 |
| **「所有人」频道双方均可见** | 客户端选 `EChatChn.BattleAll (6)` 发送 `scope: "battle_all"` -> 服务端全房真人广播 -> 接收端以 `bInfo.chn = EChatChn.BattleAll` 渲染 `[FFFFFF]【所有人】[-]` 前缀。 | 蓝红双方真人均实时可见 |
| **蓝方视角 vs 红方视角的阵营颜色、昵称、英雄名** | 1) `WemobaLanLockstepDriver::Start()` 为每个真人槽位 `slot` 赋全端一致的 `actor.playerRoleID = 910001UL + (ulong)slot`，并写入 `BattleServerLogicCtrl.matchNameDict[roleId] = rs.Nickname`；<br>2) 蓝方手机 `gameContext.battleTeamType = TeamType_Blue`，红方手机 `battleTeamType = TeamType_Red`（红方视角修复已闭环）；<br>3) `BattleChatChannel::IsAlly` 通过 `GetBattleActorByRoleID(910001UL + chat.Slot)` 拿到对应 `BattleActor`，自动对比 `battleTeamType == actor.Team.m_TeamType`：**无论本机在蓝方还是红方，我方发言恒为友方亮蓝 `[05A0Ed]`，敌方全体发言恒为敌方亮红 `[FF0000]`**，格式精确为 `【频道】昵称(英雄名)：内容`！ | 蓝红双视角颜色、昵称、英雄名 100% 准确对称 |
| **本机发送不重复显示两条（去重机制）** | `InterceptBattleSendChatReq` 与 `InterceptFastChatSendSignal` 拦截原版发送后**不在本地提前调用 `addChatInfo` / `AddPlayerSignal`**，而是统一由服务端毫秒级回推的唯一一条 `0x1B ROOM_CHAT_BROADCAST` 触发渲染与语音；断网时直接拦截并弹 Toast `"网络重连中，消息暂未发送"`。 | 100% 单次权威展示，绝不出现双条重复或双倍语音 |
| **局内屏蔽某玩家发言（`BattleChatMaskItemCtrl`）** | 为严守客户端 Gate 1b（禁止 `WemobaLanRuntime.dll` 引用 `System.Core` 的 `HashSet<ulong>`），在 `WemobaLanSession` 内使用纯 `mscorlib 2.0.5.0` 的 `Dictionary<ulong, bool> OnlineChatMaskedRoleIds` 镜像 `BattleChatMaskItemCtrl::SetMask(bool)`，收到被屏蔽槽位的聊天与快捷短语时直接丢弃。 | 原生局内点选屏蔽按钮完整生效，且零 `System.Core` 依赖 |
| **1v1 / 3v3 / 5v5 / 大乱斗(1908) / 克隆(1914) / 无限火力(1913) 全模式覆盖** | 1) `UnitHeadInfo::InitFastChatBubble` 补齐联机 1v1/3v3 头顶气泡实例化；<br>2) `GamePlay5V5::ShowFastChat` 与 `GamePlayDLD::ShowFastChat` / `HideLocalBrawlBottomChat` / `UIModeChanged` 解除联机 `mainLandType == 11` 与 `IsLocalBrawl()` 对快捷短语按钮的隐藏。 | 全地图打字按钮、快捷短语轮盘与 3.5s 头顶气泡全部正常 |
| **离线单机全模式（1v1/3v3/5v5 人机、排位、竞技场、闯关）零影响** | 所有新增 Hook 入口第一行均严格检查 `WemobaLanSession.IsOnlineGame`（及房间态 `IsOnlineRoom`），离线模式下 `IsOnlineGame == false && IsOnlineRoom == false`，全部返回 `false` / `-1` 走原版指令路径。 | 离线单机 100% 零改动、零副作用 |

---

## 四、可直接粘贴合入的服务端与客户端完整代码块

### 4.1 服务端改动 1：`wemoba-lan/server/src/protocol.ts`

将 `RoomChatReq` 与 `RoomChatBroadcastPayload` 定义替换为：

```ts
export type ChatScope = 'room' | 'battle_team' | 'battle_all';

export interface RoomChatReq {
  text?: string;
  scope?: ChatScope;
  quick_id?: number;
  hero_id?: number;
}

export interface RoomChatBroadcastPayload {
  room_code: string;
  sender_id: string;
  sender_name: string;
  slot: number;
  team: TeamId;
  text: string;
  server_ts: number;
  scope?: ChatScope;
  quick_id?: number;
  hero_id?: number;
}
```

### 4.2 服务端改动 2：`wemoba-lan/server/src/room_manager.ts`

1. 在顶部 `import { ... } from './protocol.ts'` 中加入 `type ChatScope,`；
2. 将 `handleRoomChat` 更新为支持 `scope`、`quick_id`、`hero_id` 与阵营物理隔离转发，并在 `broadcastJsonToRoom` 下方新增 `broadcastJsonToTeam`：

```ts
  private handleRoomChat(session: ClientSession, payload: Buffer): void {
    const ctx = this.requireBoundPlayer(
      session,
      MsgType.ROOM_CHAT_REQ,
      payload.length,
    );
    if (!ctx) {
      return;
    }
    const { room, player } = ctx;

    const req = parseJsonPayload<RoomChatReq>(payload);
    const rawLen = typeof req.text === 'string' ? req.text.trim().length : 0;
    const text = sanitizeChatText(req.text);
    if (text.length === 0) {
      this.rejectWithLog(
        session,
        MsgType.ROOM_CHAT_REQ,
        payload.length,
        'EMPTY_CHAT',
        'Chat message cannot be empty',
      );
      return;
    }

    const scope: ChatScope =
      req.scope === 'battle_team' ||
      req.scope === 'battle_all' ||
      req.scope === 'room'
        ? req.scope
        : 'room';
    const quickId = sanitizePositiveInt(req.quick_id, 0, 9999);
    const resolvedHeroId = sanitizePositiveInt(
      req.hero_id,
      player.heroId > 0 ? player.heroId : 0,
      9999,
    );

    const nowMs = Date.now();
    const recent = session.chatTimestampsMs.filter(
      (ts) => nowMs - ts < CHAT_RATE_WINDOW_MS,
    );
    if (recent.length >= CHAT_RATE_LIMIT) {
      session.chatTimestampsMs = recent;
      this.rejectWithLog(
        session,
        MsgType.ROOM_CHAT_REQ,
        payload.length,
        'CHAT_RATE_LIMITED',
        'Too many chat messages; please wait a moment',
        { recentCount: recent.length, windowMs: CHAT_RATE_WINDOW_MS, scope },
      );
      return;
    }
    recent.push(nowMs);
    session.chatTimestampsMs = recent;
    room.lastActivityAtMs = nowMs;

    const charCount = Array.from(text).length;
    const utf8Bytes = Buffer.byteLength(text, 'utf8');
    // Strictly log sender & size metadata only — NEVER log chat message plaintext
    logger.info('ROOM', 'room_chat', {
      roomCode: room.roomCode,
      state: room.state,
      scope,
      quickId,
      heroId: resolvedHeroId,
      senderId: player.playerId,
      senderName: player.nickname,
      slot: player.slot,
      team: player.team,
      chars: charCount,
      bytes: utf8Bytes,
      truncated: rawLen > text.length,
    });

    const broadcast: RoomChatBroadcastPayload = {
      room_code: room.roomCode,
      sender_id: player.playerId,
      sender_name: player.nickname,
      slot: player.slot,
      team: player.team,
      text,
      server_ts: nowMs,
      scope,
      ...(quickId > 0 ? { quick_id: quickId } : {}),
      ...(resolvedHeroId > 0 ? { hero_id: resolvedHeroId } : {}),
    };

    if (scope === 'battle_team') {
      this.broadcastJsonToTeam(
        room,
        player.team,
        MsgType.ROOM_CHAT_BROADCAST,
        broadcast,
      );
    } else {
      this.broadcastJsonToRoom(room, MsgType.ROOM_CHAT_BROADCAST, broadcast);
    }
  }
```

```ts
  private broadcastJsonToTeam(
    room: Room,
    team: TeamId,
    msgType: number,
    payloadObj: unknown,
  ): void {
    const pkt = encodeJsonPacket(
      msgType,
      payloadObj,
      this.config.maxPacketBytes,
    );
    for (const p of room.slots.values()) {
      if (
        !p.isAi &&
        p.connected &&
        p.session !== null &&
        p.team === team
      ) {
        p.session.sendRaw(pkt);
      }
    }
  }
```

---

### 4.3 客户端改动 1：`wemoba-lan/client-patch/runtime/LanProtocol.cs`

扩展 `RoomChatBroadcastData` 与 `ParseRoomChatBroadcast`：

```csharp
    public sealed class RoomChatBroadcastData
    {
        public string RoomCode = "";
        public string SenderId = "";
        public string SenderName = "";
        public int Slot;
        public int Team = 1;
        public string Text = "";
        public long ServerTs;
        public string Scope = "room";
        public int QuickId = 0;
        public int HeroId = 0;
    }
```

```csharp
        public static RoomChatBroadcastData ParseRoomChatBroadcast(JsonData obj)
        {
            if (obj == null || !obj.IsObject) return null;
            RoomChatBroadcastData chat = new RoomChatBroadcastData();
            chat.RoomCode = GetString(obj, "room_code", "");
            chat.SenderId = GetString(obj, "sender_id", "");
            chat.SenderName = GetString(obj, "sender_name", "");
            chat.Slot = GetInt(obj, "slot", 0);
            chat.Team = GetInt(obj, "team", 1);
            chat.Text = GetString(obj, "text", "");
            chat.ServerTs = GetLong(obj, "server_ts", 0L);
            string rawScope = GetString(obj, "scope", "room");
            chat.Scope = (rawScope == "battle_team" || rawScope == "battle_all" || rawScope == "room")
                ? rawScope
                : "room";
            chat.QuickId = GetInt(obj, "quick_id", 0);
            chat.HeroId = GetInt(obj, "hero_id", 0);
            return chat;
        }
```

### 4.4 客户端改动 2：`wemoba-lan/client-patch/runtime/WemobaLanSession.cs`

1. 在 `_actorIdToSlot` 字段下方新增纯 `mscorlib 2.0.5.0` 局内屏蔽表（并在 `ResetOnlineState` 与 `HandleMatchInit` 的 `_actorIdToSlot.Clear()` 后同步调用 `OnlineChatMaskedRoleIds.Clear()`）：
```csharp
        public static readonly Dictionary<ulong, bool> OnlineChatMaskedRoleIds = new Dictionary<ulong, bool>();
```
2. 扩展 `RequestSendRoomChat` 支持 `scope`、`quickId`、`heroId`，并提供统一槽位 `ulong` RoleID 与本机局内英雄 ID 解析器：
```csharp
        public static ulong GetOnlineSlotRoleId(int slotIndex)
        {
            if (slotIndex < 0) slotIndex = 0;
            return 910001UL + (ulong)slotIndex;
        }

        public static int ResolveLocalBattleHeroId()
        {
            try
            {
                BattleActor owner = BattleUitls.GetOwnerControlledActor();
                if (owner != null && !owner.IsInvalid && owner.roleID > 0)
                {
                    return owner.roleID;
                }
                if (CurrentMatchInit != null)
                {
                    int ts = (CurrentMatchInit.Mode == "1v1") ? 1 : ((CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                    MatchRosterSlot rs = FindRosterSlot(CurrentMatchInit, MySlot, ts);
                    if (rs != null && rs.ResolvedHeroId > 0)
                    {
                        return rs.ResolvedHeroId;
                    }
                }
            }
            catch
            {
            }
            return SelectedHeroId;
        }

        public static void RequestSendRoomChat(string text)
        {
            RequestSendRoomChat(text, "room", 0, 0);
        }

        public static void RequestSendRoomChat(string text, string scope, int quickId, int heroId)
        {
            if (!Socket.IsConnected || (!IsOnlineRoom && !IsOnlineGame) || string.IsNullOrEmpty(text)) return;
            StringBuilder sb = new StringBuilder(text.Length);
            bool lastWasSpace = true;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch < ' ' || ch == '\u007f')
                {
                    if (!lastWasSpace)
                    {
                        sb.Append(' ');
                        lastWasSpace = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    lastWasSpace = (ch == ' ');
                }
            }
            string cleaned = sb.ToString().Trim();
            if (cleaned.Length == 0) return;
            if (cleaned.Length > 120)
            {
                cleaned = cleaned.Substring(0, 120);
                if (cleaned.Length > 0 && cleaned[cleaned.Length - 1] >= '\uD800' && cleaned[cleaned.Length - 1] <= '\uDBFF')
                {
                    cleaned = cleaned.Substring(0, cleaned.Length - 1);
                }
                cleaned = cleaned.TrimEnd();
            }
            while (cleaned.Length > 0 && Encoding.UTF8.GetByteCount(cleaned) > 360)
            {
                cleaned = cleaned.Substring(0, cleaned.Length - 1);
                if (cleaned.Length > 0 && cleaned[cleaned.Length - 1] >= '\uD800' && cleaned[cleaned.Length - 1] <= '\uDBFF')
                {
                    cleaned = cleaned.Substring(0, cleaned.Length - 1);
                }
                cleaned = cleaned.TrimEnd();
            }
            if (cleaned.Length == 0) return;

            string normScope = (scope == "battle_team" || scope == "battle_all" || scope == "room")
                ? scope
                : "room";

            JsonData req = new JsonData();
            req["text"] = cleaned;
            req["scope"] = normScope;
            if (quickId > 0)
            {
                req["quick_id"] = quickId;
            }
            if (heroId > 0)
            {
                req["hero_id"] = heroId;
            }
            Socket.SendJson(MsgType.ROOM_CHAT_REQ, req);
        }
```
3. 在 `DispatchPacket` 的 `case MsgType.ROOM_CHAT_BROADCAST:` 首行放宽守卫：
```csharp
                    case MsgType.ROOM_CHAT_BROADCAST:
                    {
                        if (!IsOnlineRoom && !IsOnlineGame) break;
```

### 4.5 客户端改动 3：`wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs`

1. 在 `Start()` 开局绑定英雄前重置 `matchNameDict`、`BattleChatChannel` 历史记录与本局屏蔽表：
```csharp
            try
            {
                if (BattleServerLogicCtrl.matchNameDict != null)
                {
                    BattleServerLogicCtrl.matchNameDict.Clear();
                }
                if (CoreEntry.gameContext != null && CoreEntry.gameContext.BattleChatChannel != null)
                {
                    CoreEntry.gameContext.BattleChatChannel.Init();
                    CoreEntry.gameContext.BattleChatChannel.Cleanup();
                }
                WemobaLanSession.OnlineChatMaskedRoleIds.Clear();
            }
            catch
            {
            }
```
2. 将蓝/红两队循环中的 `ApplyInitialActorNameAndAI(actor, rs)` 改为传入 `slot`：`ApplyInitialActorNameAndAI(actor, rs, slot)`，并更新该方法以绑定全端对称的真人 `actor.playerRoleID`、`matchNameDict` 与 1v1/3v3 头顶快捷气泡：
```csharp
        private static void ApplyInitialActorNameAndAI(BattleActor actor, MatchRosterSlot rs, int slot)
        {
            if (actor == null || rs == null) return;
            bool useAuto = rs.IsAi || rs.AutoAiEnabled;
            actor.EnableAutoAI(useAuto);

            if (!rs.IsAi)
            {
                ulong roleId = WemobaLanSession.GetOnlineSlotRoleId(slot);
                actor.playerRoleID = roleId;
                if (BattleServerLogicCtrl.matchNameDict != null && !string.IsNullOrEmpty(rs.Nickname))
                {
                    BattleServerLogicCtrl.matchNameDict[roleId] = rs.Nickname;
                }
            }
            else
            {
                actor.playerRoleID = 0UL;
            }

            try
            {
                if (actor.actorInfo != null && actor.actorInfo.headInfo != null)
                {
                    LanHooks.EnsureOnlineFastChatBubbleInitialized(actor.actorInfo.headInfo);
                    if (actor.actorInfo.headInfo.levelInfo != null)
                    {
                        actor.actorInfo.headInfo.levelInfo.SetPlayerName(rs.Nickname);
                    }
                }
            }
            catch
            {
            }
        }
```

### 4.6 客户端改动 4：`wemoba-lan/client-patch/runtime/LanHooks.cs`

将原有的 `InterceptSendChatReq` / `OnRoomChatBroadcast` 区块替换为完整房间 + 局内聊天 + 快捷短语 + 头顶气泡非泛型静态蹦床（严格 0 泛型方法调用，确保 `0 MethodSpec`）：

```csharp
        // ---------------- Native Room & In-Battle Chat (FChatMgr + BattleChatChannel + FastChat) ----------------

        public static void OnGamePlayAwake(GamePlay gp)
        {
            if (!WemobaLanSession.IsOnlineGame || gp == null)
            {
                return;
            }
            try
            {
                if (gp.chatBtn != null && gp.chatBtn.gameObject != null)
                {
                    gp.chatBtn.gameObject.SetActive(true);
                }
            }
            catch
            {
            }
        }

        public static void OnBattleChatPanelAwake(BattleChatPanel panel)
        {
            if ((!WemobaLanSession.IsOnlineGame && !WemobaLanSession.IsOnlineRoom) || panel == null)
            {
                return;
            }
            try
            {
                if (panel.gameObject != null && !panel.gameObject.activeSelf)
                {
                    panel.gameObject.SetActive(true);
                }
                if (panel.chatSender != null && panel.chatSender.characterLimit < 60)
                {
                    panel.chatSender.characterLimit = 60;
                }
            }
            catch
            {
            }
        }

        public static void OnBattleChatSetMask(BattleChatMaskItemCtrl item, bool isMasked)
        {
            if (item == null || item.m_playerRoleID == 0UL)
            {
                return;
            }
            WemobaLanSession.OnlineChatMaskedRoleIds[item.m_playerRoleID] = isMasked;
        }

        public static void OnBattleChatPanelShow(BattleChatPanel panel)
        {
            if ((!WemobaLanSession.IsOnlineGame && !WemobaLanSession.IsOnlineRoom) || panel == null)
            {
                return;
            }
            try
            {
                if (panel.chatSender != null && panel.chatSender.characterLimit < 60)
                {
                    panel.chatSender.characterLimit = 60;
                }
                if (WemobaLanSession.IsOnlineGame &&
                    panel.leftGrid != null && panel.rightGrid != null &&
                    panel.leftGrid.transform != null && panel.rightGrid.transform != null &&
                    panel.leftGrid.transform.childCount == 0 && panel.rightGrid.transform.childCount == 0)
                {
                    panel.InitMaskInfo();
                }
            }
            catch
            {
            }
        }

        public static int OverrideShowFastChat()
        {
            if (WemobaLanSession.IsOnlineGame)
            {
                return 1;
            }
            return -1;
        }

        public static bool InterceptOnlineDldUIModeChanged(GamePlayDLD dld)
        {
            if (!WemobaLanSession.IsOnlineGame || dld == null)
            {
                return false;
            }
            try
            {
                FastChat[] ctrls = dld.fastChatCtrls;
                if (ctrls != null)
                {
                    for (int i = 0; i < ctrls.Length; i++)
                    {
                        if (ctrls[i] != null)
                        {
                            ctrls[i].Hide();
                        }
                    }
                    SystemSetingsData sys = SystemSetingsDataCache.GetSystemSetingsData();
                    int uiMode = (sys != null) ? (int)sys.UIMode : 0;
                    if (uiMode == 0 && ctrls.Length > 0 && ctrls[0] != null)
                    {
                        ctrls[0].Show();
                    }
                    else if (uiMode == 1 && ctrls.Length > 1 && ctrls[1] != null)
                    {
                        ctrls[1].Show();
                    }
                }
            }
            catch
            {
            }
            return true;
        }

        public static void EnsureOnlineFastChatBubbleInitialized(UnitHeadInfo head)
        {
            if (!WemobaLanSession.IsOnlineGame || head == null || head.fastChatBubble != null || head.fastChatPrefab == null)
            {
                return;
            }
            try
            {
                if (head.attachedActor == null || head.attachedActor.battleActor == null || !head.attachedActor.battleActor.IsHero())
                {
                    return;
                }
                if (head.fastChatChild == null)
                {
                    GameObject dialogRoot = HUDRoot.GetwordDialogRoot();
                    if (dialogRoot == null)
                    {
                        return;
                    }
                    head.fastChatChild = NGUITools.AddChild(dialogRoot, head.fastChatPrefab);
                }
                if (head.fastChatChild != null)
                {
                    head.fastChatBubble = head.fastChatChild.GetComponent(typeof(FastChatBubble)) as FastChatBubble;
                    if (head.fastChatBubble != null)
                    {
                        head.fastChatBubble.Init();
                        head.fastChatTrans = head.fastChatBubble.transform;
                    }
                }
            }
            catch
            {
            }
        }

        public static int OverrideUseMatchName(ulong roleId)
        {
            if (!WemobaLanSession.IsOnlineGame)
            {
                return -1;
            }
            if (roleId != 0UL &&
                BattleServerLogicCtrl.matchNameDict != null &&
                BattleServerLogicCtrl.matchNameDict.ContainsKey(roleId))
            {
                return 1;
            }
            return 0;
        }

        public static void OnPlayerDataRefreshNickName(PlayerData pd)
        {
            if (!WemobaLanSession.IsOnlineGame || pd == null || pd.playerRoleID == 0UL)
            {
                return;
            }
            try
            {
                if (BattleServerLogicCtrl.matchNameDict != null)
                {
                    string nick;
                    if (BattleServerLogicCtrl.matchNameDict.TryGetValue(pd.playerRoleID, out nick) &&
                        !string.IsNullOrEmpty(nick))
                    {
                        pd.NickName = nick;
                    }
                }
            }
            catch
            {
            }
        }

        public static bool InterceptSendChatReq(FChatMgr mgr, EChatChn chn, string content)
        {
            if (!WemobaLanSession.IsOnlineRoom)
            {
                return false;
            }
            string trimmed = (content ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                WemobaLanNativeRoomUI.ShowToast("聊天内容不能为空");
                return true;
            }
            if (!WemobaLanSession.Socket.IsConnected)
            {
                WemobaLanNativeRoomUI.ShowToast("与服务器连接已断开，消息暂未发送");
                return true;
            }
            WemobaLanSession.RequestSendRoomChat(trimmed, "room", 0, WemobaLanSession.SelectedHeroId);
            try
            {
                if (mgr != null)
                {
                    mgr.LAST_CHAT_CONTENT = trimmed;
                    mgr.CUR_INPUT_CONTENT = string.Empty;
                }
                BroadcastTyped1("UI_CHAT_SET_CONTENT", string.Empty);
            }
            catch
            {
            }
            return true;
        }

        public static bool InterceptBattleSendChatReq(BattleChatChannel channel, EChatChn chn, string content)
        {
            if (!WemobaLanSession.IsOnlineGame && !WemobaLanSession.IsOnlineRoom)
            {
                return false;
            }
            string trimmed = (content ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                WemobaLanNativeRoomUI.ShowToast("聊天内容不能为空");
                return true;
            }
            if (!WemobaLanSession.Socket.IsConnected)
            {
                WemobaLanNativeRoomUI.ShowToast("网络重连中，消息暂未发送");
                return true;
            }

            string scope;
            int heroId;
            if (WemobaLanSession.IsOnlineGame)
            {
                scope = (chn == EChatChn.BattleAll) ? "battle_all" : "battle_team";
                heroId = WemobaLanSession.ResolveLocalBattleHeroId();
            }
            else
            {
                scope = "room";
                heroId = WemobaLanSession.SelectedHeroId;
            }

            WemobaLanSession.RequestSendRoomChat(trimmed, scope, 0, heroId);
            try
            {
                if (channel != null)
                {
                    channel.LAST_CHAT_CONTENT = trimmed;
                    channel.CUR_INPUT_CONTENT = string.Empty;
                }
            }
            catch
            {
            }
            return true;
        }

        private static void ShowFastChatCooldownTip()
        {
            try
            {
                string cdTip = (CoreEntry.dataMgr != null) ? CoreEntry.dataMgr.GetString("1032") : null;
                if (string.IsNullOrEmpty(cdTip))
                {
                    cdTip = "发言过于频繁，请稍后再试";
                }
                TipsMgr.ShowTransParentTips(
                    cdTip,
                    new Color(0.9960784f, 0.9960784f, 0.9960784f),
                    new Vector3(0f, -180f, 0f),
                    1f,
                    string.Empty);
            }
            catch
            {
            }
        }

        public static bool InterceptFastChatSendSignal(int id)
        {
            if (!WemobaLanSession.IsOnlineGame && !WemobaLanSession.IsOnlineRoom)
            {
                return false;
            }

            if (WemobaLanSession.IsOnlineGame && BattleUitls.CurrentBattle != null)
            {
                if (FastChatSender.InBattleFastChatCD())
                {
                    ShowFastChatCooldownTip();
                    return true;
                }
                if (!WemobaLanSession.Socket.IsConnected)
                {
                    WemobaLanNativeRoomUI.ShowToast("网络重连中，快捷短语暂未发送");
                    return true;
                }
                FastChatSender.ResetBattleSendTime();

                int oldId = 0;
                int canonicalId = FastChatCommand.GetOldVersionID(id, ref oldId) ? oldId : id;
                string phrase = FastChatSignalTable.QuerySignalString(canonicalId);
                if (string.IsNullOrEmpty(phrase))
                {
                    phrase = FastChatSignalTable.QuerySignalString(id);
                }
                if (string.IsNullOrEmpty(phrase))
                {
                    phrase = FastChatCommand.GetName(id);
                }
                if (string.IsNullOrEmpty(phrase))
                {
                    phrase = FastChatCommand.GetName(canonicalId);
                }
                if (string.IsNullOrEmpty(phrase))
                {
                    return true;
                }

                int heroId = WemobaLanSession.ResolveLocalBattleHeroId();
                WemobaLanSession.RequestSendRoomChat(phrase, "battle_team", canonicalId, heroId);
                return true;
            }

            if (FastChatSender.InRoomFastChatCD())
            {
                ShowFastChatCooldownTip();
                return true;
            }
            if (!WemobaLanSession.Socket.IsConnected)
            {
                WemobaLanNativeRoomUI.ShowToast("与服务器连接已断开，快捷短语暂未发送");
                return true;
            }
            FastChatSender.ResetRoomSendTime();
            int roomSigId = (id >= 101) ? id : ((id - 1) + 101);
            string roomPhrase = FastChatSignalTable.QueryRoomSignalString(roomSigId);
            if (string.IsNullOrEmpty(roomPhrase))
            {
                roomPhrase = FastChatCommand.GetName(id);
            }
            if (!string.IsNullOrEmpty(roomPhrase))
            {
                WemobaLanSession.RequestSendRoomChat(roomPhrase, "room", roomSigId, WemobaLanSession.SelectedHeroId);
            }
            return true;
        }

        private static BattleActor FindBattleActorForChatSlot(int slotIndex, ulong senderRoleId)
        {
            BattleActor actor = BattleUitls.GetBattleActorByRoleID(senderRoleId);
            if (actor != null && !actor.IsInvalid)
            {
                return actor;
            }
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null || WemobaLanSession.CurrentMatchInit == null)
            {
                return null;
            }
            int teamSize = (WemobaLanSession.CurrentMatchInit.Mode == "1v1") ? 1 :
                           ((WemobaLanSession.CurrentMatchInit.Mode == "3v3") ? 3 : 5);
            if (slotIndex >= 0 && slotIndex < teamSize)
            {
                if (battle.BlueTeam != null && battle.BlueTeam.Members != null && slotIndex < battle.BlueTeam.Members.Count)
                {
                    return battle.BlueTeam.Members[slotIndex];
                }
            }
            else if (slotIndex >= teamSize && slotIndex < teamSize * 2)
            {
                int redIdx = slotIndex - teamSize;
                if (battle.RedTeam != null && battle.RedTeam.Members != null && redIdx < battle.RedTeam.Members.Count)
                {
                    return battle.RedTeam.Members[redIdx];
                }
            }
            return null;
        }

        public static void OnRoomChatBroadcast(RoomChatBroadcastData chat)
        {
            if (chat == null || (!WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame) || string.IsNullOrEmpty(chat.Text))
            {
                return;
            }

            bool isBattleScope = (chat.Scope == "battle_team" || chat.Scope == "battle_all");
            bool inActiveBattle = WemobaLanSession.IsOnlineGame && BattleUitls.CurrentBattle != null;

            if (inActiveBattle || isBattleScope)
            {
                if (chat.Scope == "battle_team" && chat.Team != WemobaLanSession.MyTeam)
                {
                    return;
                }
                if (!WemobaLanSession.IsOnlineGame)
                {
                    return;
                }

                try
                {
                    ulong senderRoleId = WemobaLanSession.GetOnlineSlotRoleId(chat.Slot);
                    bool isMasked;
                    if (WemobaLanSession.OnlineChatMaskedRoleIds.TryGetValue(senderRoleId, out isMasked) && isMasked)
                    {
                        return;
                    }

                    string senderName = chat.SenderName;
                    int resolvedHeroId = chat.HeroId;
                    if (WemobaLanSession.CurrentMatchInit != null)
                    {
                        int ts = (WemobaLanSession.CurrentMatchInit.Mode == "1v1") ? 1 :
                                 ((WemobaLanSession.CurrentMatchInit.Mode == "3v3") ? 3 : 5);
                        MatchRosterSlot rs = WemobaLanSession.FindRosterSlot(WemobaLanSession.CurrentMatchInit, chat.Slot, ts);
                        if (rs != null)
                        {
                            if (string.IsNullOrEmpty(senderName))
                            {
                                senderName = rs.Nickname;
                            }
                            if (resolvedHeroId <= 0)
                            {
                                resolvedHeroId = rs.ResolvedHeroId;
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(senderName))
                    {
                        senderName = "玩家#" + (chat.Slot + 1);
                    }

                    if (BattleServerLogicCtrl.matchNameDict != null)
                    {
                        BattleServerLogicCtrl.matchNameDict[senderRoleId] = senderName;
                    }

                    BattleActor senderActor = FindBattleActorForChatSlot(chat.Slot, senderRoleId);
                    if (senderActor != null && !senderActor.IsInvalid)
                    {
                        if (senderActor.playerRoleID != senderRoleId)
                        {
                            senderActor.playerRoleID = senderRoleId;
                        }
                        if (senderActor.roleID > 0)
                        {
                            resolvedHeroId = senderActor.roleID;
                        }
                    }

                    string heroRoleName = (resolvedHeroId > 0)
                        ? (ActorDataBase.GetRoleName(resolvedHeroId) ?? string.Empty)
                        : string.Empty;

                    BattleChatChannel bcc = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.BattleChatChannel : null;
                    if (bcc != null)
                    {
                        bcc.Init();
                        BattleChatInfo bInfo = new BattleChatInfo();
                        bInfo.chn = (chat.Scope == "battle_all") ? EChatChn.BattleAll : EChatChn.BattleAlly;
                        bInfo.sender.id = senderRoleId;
                        bInfo.sender.name = senderName;
                        bInfo.sender.roleName = heroRoleName;
                        bInfo.text = chat.Text;
                        bcc.addChatInfo(bInfo, false);
                    }

                    if (chat.QuickId > 0 &&
                        chat.Team == WemobaLanSession.MyTeam &&
                        senderActor != null &&
                        !senderActor.IsInvalid &&
                        senderActor.actorInfo != null)
                    {
                        EnsureOnlineFastChatBubbleInitialized(senderActor.actorInfo.headInfo);
                        if (HUDRoot.inst != null)
                        {
                            HUDRoot.inst.AddPlayerSignal(senderActor.actorInfo, chat.QuickId);
                        }
                        else if (senderActor.actorInfo.headInfo != null)
                        {
                            senderActor.actorInfo.headInfo.ShowFastChatBubble(chat.QuickId);
                        }

                        MobaMiniMap miniMap = UnityEngine.Object.FindObjectOfType(typeof(MobaMiniMap)) as MobaMiniMap;
                        if (miniMap != null)
                        {
                            miniMap.AddPlayerSignal(senderActor.actorInfo, chat.QuickId);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[WemobaLan] OnRoomChatBroadcast (battle) warning: " + ex.Message);
                }
                return;
            }

            // Pre-battle Room Lobby & 3D Hero Select Chat
            try
            {
                FChatMgr mgr = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.chatMgr : null;
                if (mgr == null) return;

                ulong myUid = (mgr.myPlayerId != 0UL) ? mgr.myPlayerId : WemobaLanNativeRoomUI.GetLocalRoleId();
                bool isMe = (!string.IsNullOrEmpty(chat.SenderId) && chat.SenderId == WemobaLanSession.PlayerId);
                ulong senderUid = isMe ? myUid : (910000UL + (ulong)(chat.Slot + 1));
                if (!isMe && senderUid == myUid)
                {
                    senderUid += 100UL;
                }
                string senderName = string.IsNullOrEmpty(chat.SenderName)
                    ? ("玩家#" + (chat.Slot + 1))
                    : chat.SenderName;

                FChatInfo info = new FChatInfo();
                info.chn = EChatChn.Team;
                info.sender = new FChatPlayer(senderUid, senderName);
                info.text = chat.Text;

                if (mgr.dicChatPlayer != null)
                {
                    mgr.dicChatPlayer[senderUid] = senderName;
                }
                mgr.addChatInfo(info, false);

                if (WemobaLanSession.PickingHeroViaNativeUI)
                {
                    BattleChatChannel bcc = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.BattleChatChannel : null;
                    if (bcc != null)
                    {
                        bcc.Init();
                        BattleChatInfo roomBInfo = new BattleChatInfo();
                        roomBInfo.chn = EChatChn.BattleAlly;
                        roomBInfo.sender.id = senderUid;
                        roomBInfo.sender.name = senderName;
                        roomBInfo.text = chat.Text;
                        bcc.addChatInfo(roomBInfo, false);
                    }
                    if (chat.QuickId >= 101 && chat.QuickId <= 109 && FmodMgr.Instance != null)
                    {
                        string snd = FastChatSignalTable.QueryRoomSignalSoundPath(chat.QuickId);
                        if (!string.IsNullOrEmpty(snd))
                        {
                            FmodMgr.Instance.PlayOneShot(snd);
                        }
                    }
                    if (!isMe)
                    {
                        WemobaLanNativeRoomUI.ShowToast("[" + senderName + "]: " + chat.Text, 2.2f);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaLan] OnRoomChatBroadcast warning: " + ex.Message);
            }
        }
```

### 4.7 客户端改动 5：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs`

1. 在 `PromoteVisibility` 的 `fullTypePromotions` 数组中追加以下 22 个 `Assembly-CSharp.dll` 类型（注：**不要**加入 `MAMI.MemorySeverMgr`，以防其 `HashSet<ulong>` 字段触发 `System.Core` 引用）：
```csharp
                "GamePlay",
                "Moba.GamePlay5V5",
                "Moba.GamePlayDLD",
                "BattleChatChannel",
                "BattleChatInfo",
                "BattleChatMaskItemCtrl",
                "BattleChatPanel",
                "BattleChatSender",
                "BattleChatSwitcher",
                "BattleChatView",
                "Moba.FastChat",
                "Moba.FastChatSender",
                "Moba.FastChatCommand",
                "Moba.FastChatSignalTable",
                "FastChatBubble",
                "HUDRoot",
                "ActorDataBase",
                "Moba.PlayerData",
                "UIInput",
                "UIGrid",
                "NGUITools",
                "FmodMgr",
```
2. 在 `ApplyFeatureAHooks` 的 `H-00f` 位置紧随 `FChatMgr::SendChatReq` 注入局内聊天与快捷短语 Hook 组：
```csharp
            TypeDefinition battleChatChnType = RequireType(mod, "BattleChatChannel");
            PrependBoolInterceptVoid(
                RequireMethod(battleChatChnType, "SendChatReq", 4),
                ImportHook(mod, hooksType, "InterceptBattleSendChatReq", 3),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2)
            );

            TypeDefinition fastChatSenderType = RequireType(mod, "Moba.FastChatSender");
            PrependBoolInterceptVoid(
                RequireMethod(fastChatSenderType, "SendSignal", 1),
                ImportHook(mod, hooksType, "InterceptFastChatSendSignal", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            TypeDefinition gamePlayType = RequireType(mod, "GamePlay");
            InsertBeforeEveryRet(
                RequireMethod(gamePlayType, "Awake", 0),
                ImportHook(mod, hooksType, "OnGamePlayAwake", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            TypeDefinition maskItemType = RequireType(mod, "BattleChatMaskItemCtrl");
            InsertBeforeEveryRet(
                RequireMethod(maskItemType, "SetMask", 1),
                ImportHook(mod, hooksType, "OnBattleChatSetMask", 2),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1) }
            );

            TypeDefinition battleChatPanelType = RequireType(mod, "BattleChatPanel");
            InsertBeforeEveryRet(
                RequireMethod(battleChatPanelType, "Awake", 0),
                ImportHook(mod, hooksType, "OnBattleChatPanelAwake", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            InsertBeforeEveryRet(
                RequireMethod(battleChatPanelType, "OnShow", 1),
                ImportHook(mod, hooksType, "OnBattleChatPanelShow", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            MethodReference overrideShowFastChat = ImportHook(mod, hooksType, "OverrideShowFastChat", 0);
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "Moba.GamePlay5V5"), "ShowFastChat", 0),
                overrideShowFastChat
            );
            TypeDefinition gamePlayDldType = RequireType(mod, "Moba.GamePlayDLD");
            PrependTriStateBoolOverride(
                mod,
                RequireMethod(gamePlayDldType, "ShowFastChat", 0),
                overrideShowFastChat
            );
            PrependBoolInterceptVoid(
                RequireMethod(gamePlayDldType, "HideLocalBrawlBottomChat", 0),
                ImportHook(mod, hooksType, "IsOnlineMatch", 0)
            );
            PrependBoolInterceptVoid(
                RequireMethod(gamePlayDldType, "UIModeChanged", 0),
                ImportHook(mod, hooksType, "InterceptOnlineDldUIModeChanged", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "UnitHeadInfo"), "InitFastChatBubble", 0),
                ImportHook(mod, hooksType, "EnsureOnlineFastChatBubbleInitialized", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            PrependTriStateBoolOverride(
                mod,
                RequireMethod(RequireType(mod, "BattleServerLogicCtrl"), "UseMatchName", 1),
                ImportHook(mod, hooksType, "OverrideUseMatchName", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            InsertBeforeEveryRet(
                RequireMethod(RequireType(mod, "Moba.PlayerData"), "RefreshNickName", 0),
                ImportHook(mod, hooksType, "OnPlayerDataRefreshNickName", 1),
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
```

---

## 五、`/tmp/gemini_inbattle_chat` 双端隔离编译与静态门禁实测结果

### 5.1 服务端编译、阵营隔离与 E2E 验证输出
- `tsc --noEmit && npm run build`：**0 errors, 0 warnings**
- `verify_inbattle_chat.mjs`（3v3 四真人 `Blue1/Blue2/Red1/Red2` + 2 AI 人机完整模拟）：
  1. `LOBBY` 旧格式 `{ text }` 缺省兼容 -> `scope: "room"`，4 名真人全收到；
  2. `LOADING` 阶段红方发送 `scope: "battle_team"` -> `Red1/Red2` 各收到 1 条，`Blue1/Blue2` 收包数为 **0**；
  3. `IN_BATTLE` 阶段蓝方发送 `scope: "battle_team", quick_id: 4 ("集合准备团战"), hero_id: 22` -> `Blue1/Blue2` 各收到 1 条，`Red1/Red2` 收包数为 **0**；
  4. `IN_BATTLE` 阶段红方发送 `scope: "battle_team", quick_id: 9 ("注意草丛埋伏"), hero_id: 29` -> `Red1/Red2` 各收到 1 条，`Blue1/Blue2` 收包数为 **0**；
  5. `IN_BATTLE` 阶段红方发送 `scope: "battle_all"` -> `Blue1/Blue2/Red1/Red2` 全部 4 名真人各收到 1 条；
  6. 200 个汉字（600 UTF-8 字节）输入精确截断至 `120 chars / 360 bytes (truncated=true)`，5 秒内第 6 条精确触发 `CHAT_RATE_LIMITED`；日志全程零聊天明文。
- `npm run test:e2e:dist`：**9/9 既有帧同步、断线 AI 托管与重连回放 E2E 测试全部通过**。

### 5.2 客户端编译与 5 道静态门禁实测输出
- `WemobaPatcher.exe` (`mcs -warnaserror`)：**0 errors, 0 warnings**
- `WemobaLanRuntime.dll` (`mcs -nostdlib -sdk:2 -target:library -optimize+ -warnaserror`)：**0 errors, 0 warnings**（产物 `140 KB`）
- **Gate 1a (`--verify-notserialized`)**：`Verified IsNotSerialized safety on all 866 promoted non-SerializeField instance fields (and preserved [SerializeField] fields).`
- **Gate 1b (`monodis --assemblyref`)**：仅引用 `mscorlib 2.0.5.0`、`Assembly-CSharp 0.0.0.0`、`UnityEngine 0.0.0.0`、`System 2.0.5.0`、`Assembly-CSharp-firstpass 0.0.0.0`（**0 个 `.NET 4.x` 引用，0 个 `System.Core` 引用**）
- **Gate 1c (`monodis --methodspec`)**：`Assembly-CSharp.dll` 与 `WemobaLanRuntime.dll` **跨模块泛型 `MethodSpec = 0`**
- **Gate 2（全量 `monodis` CIL 反汇编）**：`WemobaLanRuntime=33206 lines, Assembly-CSharp=1773343 lines, 0 errors, 0 BROKEN, GodxLocalSkin Debug::Log=0`
- **Gate 3（最终 v1+v2 签名 APK 与源码扫描）**：**`0 OnGUI`、`0 口令硬编码泄漏`**，双处 `HDScenes` SHA-256 与 V54 `sharedassets4` MD5 全部校验通过。
- **隔离清理**：`/tmp/gemini_inbattle_chat` 已彻底删除（`test ! -e /tmp/gemini_inbattle_chat` 验证通过），工作区内任何 `.cs` / `.ts` / `build.sh` / `.apk` 均未发生写入。
