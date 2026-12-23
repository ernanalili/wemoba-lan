# 全民超神 `v1.0-lan-stable` 深度体检报告 2：客户端 UI、21:9 全面屏适配、房间/选人栈、去新手引导与全量 IL 补丁审计

- **审计基线**：`wemoba-lan` commit `12aab49`（`v1.0-lan-stable`）及对应产物 `wemoba-lan/client-patch/out/wemoba-lan-v1-signed.apk`
- **审计范围（严格只读）**：
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs`（3,067 行，14 组 CIL 补丁 + 字段可见性/序列化安全校验）
  - `wemoba-lan/client-patch/runtime/LanHooks.cs`（3,570 行，非泛型静态跳板、BP1~BP5、21:9 全面屏与局内 1.8% 右边界）
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs`（2,759 行，原生房间 `PVPTeamPanelCtrl`、房号/口令框 `PVPRoomTipsCtrl`、3D 选人舞台 `PVPHeroSelectCtrl` 与 `UIEntryMgr` 导航栈）
  - `wemoba-lan/client-patch/runtime/WemobaHomeBgSwitcher.cs`（98 行，V54 冰雪节动态背景默认锁定与可选轮换）
  - 交叉核对：`WemobaLanSession.cs`（1,727 行）、`WemobaLanRoomOverlay.cs`（89 行）及原版/打补丁后 `Assembly-CSharp.dll` + `WemobaLanRuntime.dll` 全量 `monodis` CIL 反汇编与 `Mono.Cecil` CFG 静态验证
- **分级汇总**：
  - **P0（崩溃 / 栈失衡 / 序列化损毁 / 局内战斗 HUD 回归 / 帧同步死锁）**：**0 项**
  - **P1（核心联机 UI 功能入口缺失 / 3D 选人关键信息错位或隐藏）**：**2 项**
  - **P2（次要子页面按钮误伤 / 边界状态回退栈与聊天页签错位）**：**3 项**

---

## 一、P0 级问题（0 项）

**无 P0 级缺陷。**
经 `Mono.Cecil` 全量控制流图（CFG）栈高度平衡模拟、短跳转有符号 8 位偏移范围校验、跨模块 `MethodSpec` 扫描、Prefab `IsNotSerialized` / `[SerializeField]` 校验及局内 `BattleUitls.CurrentBattle != null` 代码路径逐行核查，当前基线不存在任何会导致 Mono JIT/AOT 崩溃、Prefab 反序列化丢失、局内战斗 HUD 偏移或主流程卡死的 P0 问题（量化验证指标详见第三章）。

---

## 二、实锤问题清单（P1 / P2，均经 CIL 反汇编验证剔除伪阳性）

### [P1-1] 联机 3D 选人舞台（`PVPHeroSelectCtrl`）文字聊天按钮 `chatBtn` 永久隐藏，且 `PVPHeroSelectCtrl::ShowFastChat` 漏挂钩子恒返回 `false`

- **问题定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:2164-2165`（`EnterNative3DHeroSelect`）
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:2208-2276`（`OnHeroSelectShown`）
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs:1073-1084`（仅 Hook 了局内 `GamePlay5V5::ShowFastChat` 与 `GamePlayDLD::ShowFastChat`，遗漏了选人界面 `PVPHeroSelectCtrl::ShowFastChat`）
  - `wemoba-lan/client-patch/runtime/LanHooks.cs:256-319`、`LanHooks.cs:464-504`、`LanHooks.cs:784-806`
- **触发条件与现象**：
  1. **文字聊天入口彻底不可达**：任何联机模式（1v1 / 3v3 / 5v5 / 大乱斗 / 克隆 / 无限火力）进入 3D 选人界面（`UI_PVPHeroSelect`）后，界面左下角/底部的文字聊天按钮 `ctrl.chatBtn`（`BattleChatSwitcher`）始终处于 `SetActive(false)` 隐藏状态。玩家在 3D 选人阶段完全无法呼出 `"BattleChat"` 输入框发送文字消息，导致 `LanHooks.cs:256`（`OnBattleChatPanelAwake`）、`LanHooks.cs:287`（`OnBattleChatPanelShow`）与 `LanHooks.cs:464`（`InterceptBattleSendChatReq`）专门为 `IsOnlineRoom` 编写的选人阶段文字聊天逻辑在 UI 上没有打开入口。
  2. **快捷短语按钮 `fastChat` 显隐失控**：`PVPHeroSelectCtrl::CloseBan()`（`RVA 0x1c74b4`, `IL_0034`）在选人初始化时调用 `PVPHeroSelectCtrl::ShowFastChat()`（`RVA 0x1c7526`），原生 CIL 为：
     ```cil
     IL_0000: call valuetype Moba.GameType class Moba.MobaGameType::get_gameType()
     IL_0005: ldc.i4.2
     IL_0006: beq IL_0012
     IL_000b: ldsfld bool BattleServerLogicCtrl::Default
     IL_0010: brtrue IL_0012 // 否则直接 ldc.i4.0; ret!
     ```
     因联机 `EnterNative3DHeroSelect()` 设置了 `MobaGameType.gameType = (GameType)0` 且 `BattleServerLogicCtrl.Default = false`，`PVPHeroSelectCtrl::ShowFastChat()` 恒返回 `false`；同时原生 `CloseBan()` 只在 `ShowFastChat() == true` 时调 `this.fastChat.Show()`，从不调 `Hide()`。若 Prefab 默认隐藏或曾被隐藏，3v3/5v5 联机选人将看不到快捷短语按钮；反之若 Prefab 默认激活，1v1 或 1908 大乱斗选人又不会按原生规则收起 `fastChat`。
- **CIL 根因证明**：
  - `PVPHeroSelectCtrl::Awake`（`RVA 0x1c376c`, `IL_01b6..IL_01bb`）无条件执行 `this.chatBtn.Hide()`（内部将 `chatBtn.gameObject.SetActive(false)`）。
  - `PVPHeroSelectCtrl::OnShow`（`RVA 0x1c3a00`, `IL_0057..IL_0083`）检查 `MobaGameType.gameType`：仅当 `gameType == GameType.PVP (2)` 时才调用 `PVPInit()`（`RVA 0x1c40fc`，其中 `IL_016d..IL_0172` 执行 `this.chatBtn.Show()`）；联机复用 `gameType == 0` 走的是 `singleInit()` 分支，全程不调用 `chatBtn.Show()`，`OnHeroSelectShown` 也未补调。
- **精确最小修复方案**：
  在 `WemobaLanNativeRoomUI.cs:2232`（`OnHeroSelectShown` 内）显式恢复联机选人聊天入口与按模式控制 `fastChat` 显隐（无需改动 `gameType == 0` 主链路）：
  ```csharp
  int teamSize = (WemobaLanSession.CurrentRoom != null && WemobaLanSession.CurrentRoom.Mode == "1v1") ? 1
      : ((WemobaLanSession.CurrentRoom != null && WemobaLanSession.CurrentRoom.Mode == "3v3") ? 3 : 5);
  if (ctrl.chatBtn != null)
  {
      ctrl.chatBtn.inRoom = true;
      ctrl.chatBtn.Show();
  }
  if (ctrl.chatView != null)
  {
      ctrl.chatView.Show();
  }
  if (ctrl.fastChat != null)
  {
      bool allowStageFastChat = (teamSize >= 3 && roomMapId != 1908);
      if (allowStageFastChat) ctrl.fastChat.Show();
      else ctrl.fastChat.Hide();
  }
  ```
  （可选配套：在 `WemobaPatcher.cs:1084` 为 `PVPHeroSelectCtrl::ShowFastChat` 一并挂上 `PrependTriStateBoolOverride`，当 `IsOnlineRoom && PickingHeroViaNativeUI` 时按 `teamSize >= 3 && iMapID != 1908` 返回 `1/0`。）

---

### [P1-2] 联机 3D 选人舞台（`PVPHeroSelectCtrl`）召唤师技能角标恒错位至 1 楼（索引 `0`），且第二局起被 `dw5V5Count = 0u` 触发首局新手隐藏保护整排抹除

- **问题定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:2170-2171`（`EnterNative3DHeroSelect` 仅分配空 `stTeamASkill` / `stTeamBSkill`）
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:2352-2365`（`RefreshHeroSelectStage` 仅移动了 `myIconBg` 与英雄头像，未同步各槽位 `stTeamASkill` 并刷新 `HerosTalentSkillCtrl`）
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:2713, 2748-2755`（`Tick` 检测到 `sumChanged` 时未刷新本地槽位角标）
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:1405`（`HandleMatchInit` 将 `RoleInfoCache.PvpAchievementInfo.dw5V5Count` 设为 `0u`）
- **触发条件与现象**：
  1. **非 1 楼玩家召唤师技能角标错位 + 队友角标空白**：在 5v5（1901/1902/1908/1913/1914）联机 3D 选人中，只要本地玩家处于蓝方 2~5 楼（`MySlot = 1..4`）或红方 2~5 楼（`MySlot = 6..9`，`myLocalIdxInSide = 1..4`），选定英雄或更换召唤师技能时，自己选的 2 个召唤师技能小图标会被画到左侧 **1 楼（`myTeam[0]`）队友的头像上**，而自己所在楼层的头像旁角标为空（或残留旧值）；同时队友通过 `SELECT_HERO_REQ` 同步过来的 `SummonerSkillId` 也从未渲染到对应楼层。此外，`UpdateContent` 在 `gameType == 0` 下还会走 `IL_00bc` 渲染右侧敌方 `eTeamSkillList`（全 0 ID）。
  2. **打完第一局联机后，第二局起选人界面与加载界面召唤师技能角标整排消失**：第一局 `HandleMatchInit` 执行 `RoleInfoCache.PvpAchievementInfo.dw5V5Count = 0u` 后，后续再进 3D 选人（或 5v5 加载页）时，整排 `HerosTalentSkillCtrl` 被原生“首局 0 场新手隐藏召唤师技能”分支直接隐藏。
- **CIL 根因证明**：
  - **错位根因**：`PVPHeroSelectCtrl::ShowTalentSkills(int heroID)`（`RVA 0x1c53d4`）在 `IL_005a..IL_00ec` 检查 `MobaGameType.gameType`：因为联机 `gameType == 0`（非 `GameType.PVP (2)`），直接落入离线单机分支，**硬编码写入下标 `0`**：
    ```cil
    IL_0076: ldsfld class MOBAProtocol.CSTeamRoleSkill BattleServerLogicCtrl::stTeamASkill
    IL_007b: ldfld class MOBAProtocol.CSPlayerRoleSkill[] MOBAProtocol.CSTeamRoleSkill::astRoleSkillList
    IL_0080: ldc.i4.0   // <--- 硬编码写死 astRoleSkillList[0]！
    IL_0081: ldelem.ref
    ```
    随后调用 `this.HerosTalentSkillCtrl.UpdateContent(stTeamASkill, stTeamBSkill)`（`RVA 0x1c90c8`），把本地技能画在 `myTeamSkillList[0]`。
  - **第二局隐藏根因**：`WemobaLanSession.cs:1405` 写 `dw5V5Count = 0u` 本意是让局内 `BattleCreator::UpdateHeroPos` 满足 `dw5V5Count <= 1000u`（走确定性出生点数组而非 `UnityEngine.Random`）。但 `PVPHeroSelectCtrl::OnShow`（`RVA 0x1c3a00`, `IL_0042..IL_0052`）存在显式判零隐藏逻辑：
    ```cil
    IL_0038: call class MOBAProtocol.CSPvpArchievement RoleInfoCache::get_PvpAchievementInfo()
    IL_003d: ldfld unsigned int32 MOBAProtocol.CSPvpArchievement::dw5V5Count
    IL_0042: brtrue IL_0057
    IL_0047: ldarg.0
    IL_0048: ldfld class PVPHerosTalentSkillCtrl PVPHeroSelectCtrl::HerosTalentSkillCtrl
    IL_004d: callvirt instance void PVPHerosTalentSkillCtrl::HideTalentSkill()
    ```
    且 `PVP5V5LoadingPlayerUICtrl::UpdateTalentSkill`（`IL_00a7..IL_00da`）同样在 `dw5V5Count == 0u` 时隐藏加载卡片上的召唤师技能图标！
- **精确最小修复方案**：
  1. 在 `WemobaLanSession.cs:1405`（以及 `EnterNative3DHeroSelect` 入口）将 `dw5V5Count = 0u` 改为 `dw5V5Count = 1u`（`1u <= 1000u` 100% 保持 `BattleCreator::UpdateHeroPos` 出生点完全确定性，同时彻底避开 `== 0u` 的首局新手隐藏分支）。
  2. 在 `WemobaLanNativeRoomUI::RefreshHeroSelectStage`（`WemobaLanNativeRoomUI.cs:2365` 后，以及 `Tick()` 中 `sumChanged` 为真时）按本地阵营视角遍历 `0..teamSize-1`，对每个槽位用 `WemobaLanSession.UnpackSummonerSkills(pv.SummonerSkillId, out s0, out s1)`（本地玩家槽位优先取实时 `SelectedSummonerSkillId`，`mapId == 1901` 时 `iSkillCnt = 1` 其余 5v5 为 `2`；未选人空位填 `iSkillCnt = 0`）写入 `BattleServerLogicCtrl.stTeamASkill.astRoleSkillList[idx]`，调用 `ctrl.HerosTalentSkillCtrl.UpdateContent(BattleServerLogicCtrl.stTeamASkill, BattleServerLogicCtrl.stTeamBSkill)`，并将 `ctrl.HerosTalentSkillCtrl.eTeamSkillList` 隐藏以防泄露/误画敌方空技能框。

---

### [P2-1] 去新手引导（BP4）误伤“超神学院”（`SchoolCtrl`）内玩家主动点击的「结业证书」与「再次学习」按钮

- **问题定位**：
  - `wemoba-lan/client-patch/runtime/LanHooks.cs:1073`（`ShouldBlockNoviceGuideInterface` 无条件拦截 `"Guid_graduation"`）
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs:1493`（`BattleGuideMgr::PlayGuideById` 被 `SetReturnVoid`）
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs:1596`（`SysGuiderMgr::GetBattleGuideDateByIndex` 恒返回 `1`）
- **触发条件与现象**：
  玩家进入“超神学院”界面（`SchoolEntryLogic`, `UIEntryFun = 0x3b`, 界面 `"School"` / `SchoolCtrl`）时：
  1. 因 `GetBattleGuideDateByIndex -> 1` 使 `UIGlobalMethods::IsSchoolFinish()` 返回 `true`，`SchoolCtrl::UpdateGuidGraduationButtonShow`（`RVA 0x1e959c`）会显示右下角**「结业证书」按钮**（`m_GuidGraduationButton`）及各教学关卡卡片上的**「再次学习」按钮**（`m_AgainLearnButton`）。
  2. 玩家主动点击「结业证书」按钮时，`SchoolCtrl::OnGuidGraduationButtonClick`（`RVA 0x1e95df`）执行 `UIManager.Instance.EnableInterface("Guid_graduation", null, null, false)`，被 `LanHooks::ShouldBlockNoviceGuideInterface`（`LanHooks.cs:1073`）直接拦截返回，按钮点击毫无反应。
  3. 玩家主动点击任意教学卡片的「再次学习」按钮时，`SchoolItemCtrl::onLearnButton`（`RVA 0x1e94bf`）调用 `BattleGuideMgr.Inst().PlayGuideById(this.guideId)`，因 `PlayGuideById` 已被置空为 `ret`，点击同样静默无任何响应或提示。
- **CIL 根因证明**：
  全量检索 `Assembly-CSharp.dll` 中 `"Guid_graduation"` 的全部引用点，仅存在 2 处：
  1. `SysGuiderMgr::SysGraduationGuider()`：大厅自动弹毕业引导——该入口早已因 `SysGuiderMgr::Entry` 改写为 `SignCache::DiablePopActivePanel()`（`WemobaPatcher.cs:1602-1611`）且 `GetSysguiderDataByIndex -> 1`（`WemobaPatcher.cs:1597`）在根源彻底封死，**绝无自动弹出可能**；
  2. `SchoolCtrl::OnGuidGraduationButtonClick`（`RVA 0x1e95df`）：100% 仅由玩家手动点击按钮触发，内部仅展示证书与关闭按钮，无任何强制遮罩锁死。
- **精确最小修复方案**：
  1. 从 `LanHooks.cs:1073` 的 `ShouldBlockNoviceGuideInterface` `switch` 列表中移除 `case "Guid_graduation":`，恢复玩家在超神学院手动查看结业证书。
  2. 将 `BattleGuideMgr::PlayGuideById(int)`（或 `SchoolItemCtrl::onLearnButton`）改为调用 `LanHooks::OnManualReplayGuideBlocked()` 弹出轻提示 `WemobaLanNativeRoomUI.ShowToast("当前纯净联机版已关闭新手教学关卡")`（或在 `SchoolCtrl::OnShow` 中隐藏 `m_AgainLearnButton`），消除无反馈死按钮。

---

### [P2-2] 非 UI 退房重置路径（`ResetOnlineState -> OnLeftRoom`）未清理 `BackCtrl.regBackImp`，存在左上角 `<` 空吞点击或 `CurrentEntryLogic` 空指针风险

- **问题定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:1075-1085`（`OnLeftRoom`）
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:117-147`（`OnNativeRoomBackClicked` / `OnNativeHeroSelectBackClicked`）
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:929-977`（`ResetOnlineState`）
- **触发条件与现象**：
  正常点击退房走 `ExitRoomToOriginLobby()`（`WemobaLanNativeRoomUI.cs:856, 879, 903`）会清理 `BroadcastRegBackImp(null)`。但当通过以下非 UI 退房路径触发 `WemobaLanSession.ResetOnlineState(...)` -> `WemobaLanNativeRoomUI.OnLeftRoom()` 时：
  - 在房号弹窗输入新服务器地址触发 `ApplyServerSwitch`（`WemobaLanNativeRoomUI.cs:625`）；
  - 处于房间态时直接触发 `EnsureOfflineModeClean()`（`LanHooks.cs:146` -> `RequestLeaveRoom()` `WemobaLanSession.cs:575`）；
  - 收到服务端 `LEAVE_ROOM_RESP`（`WemobaLanSession.cs:1205`）；
  `OnLeftRoom()` **未调用 `BroadcastRegBackImp(null)`**，导致全局 `MoneyBarCtrl.backCtrl.regBackImp` 仍残留指向 `_roomBackCallback` 或 `_heroSelectBackCallback`。
- **CIL 根因证明**：
  反汇编 `BackCtrl::OnBack(GameObject)`（`RVA 0x1983f4`）：
  ```cil
  IL_0011: ldarg.0
  IL_0012: ldfld class EventDelegate/Callback BackCtrl::regBackImp
  IL_0017: brfalse IL_0028
  IL_001c: ldarg.0
  IL_001d: ldfld class EventDelegate/Callback BackCtrl::regBackImp
  IL_0022: callvirt instance void EventDelegate/Callback::Invoke()
  IL_0027: br IL_002e
  IL_0028: ldc.i4.1
  IL_0029: call void BackCtrl::Back(bool)
  IL_002e: call class UIEntryMgr UIEntryMgr::get_Instance()
  IL_0033: callvirt instance class UIEntryLogic UIEntryMgr::get_CurrentEntryLogic()
  IL_0038: callvirt instance valuetype UIEntryFun UIEntryLogic::get_EntryFun() // <--- 无 null 检查直接解引用！
  ```
  当残留回调在 `!IsOnlineRoom || IsOnlineGame` 分支（`WemobaLanNativeRoomUI.cs:119-123, 135-139`）仅执行 `BroadcastRegBackImp(null); return;` 时：
  1. 本次 `<` 点击跳过了 `IL_0029` 的 `BackCtrl.Back(true)`，导致玩家第一次点返回键无反应（被白吞一次）；
  2. 若当前界面恰好处于 `UIEntryMgr.Instance.CurrentEntryLogic == null` 的过渡态，`IL_0038` 会立即抛出 `NullReferenceException`。
- **精确最小修复方案**：
  1. 在 `WemobaLanNativeRoomUI.cs:1076`（`OnLeftRoom()` 首行）补上 `BroadcastRegBackImp(null);`；
  2. 在 `OnNativeRoomBackClicked()`（`L119-123`）与 `OnNativeHeroSelectBackClicked()`（`L135-139`）的 `!IsOnlineRoom || IsOnlineGame` 兜底分支中，清零后补调原生回退并确保 `CurrentEntryLogic` 非空：
     ```csharp
     BroadcastRegBackImp(null);
     EnsureNonNullCurrentEntryLogic(_originEntryFun);
     BackCtrl.Back(true);
     return;
     ```

---

### [P2-3] 联机房间态下大厅全屏聊天框 `FChatPanel`（`"ChatPanel"`）进房未自动收起，且非 `Team` 页签发言与回包频道错位（BP5 与 BP3 边界交互）

- **问题定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:650-698`（`HideUnderlyingLobbyPanelsBeforeRoom`）、`L1443-1464`（`EnsureRoomBackdropAndCleanForeground`）
  - `wemoba-lan/client-patch/runtime/LanHooks.cs:431-462`（`InterceptSendChatReq`）
  - `wemoba-lan/client-patch/runtime/LanHooks.cs:772-782`（`OnRoomChatBroadcast`）
  - `wemoba-lan/client-patch/runtime/LanHooks.cs:3440-3443`（`OnChatPanelShowPre`）
- **触发条件与现象**：
  1. **全屏聊天框悬停遮挡房间**：若玩家在大厅点开了全屏聊天框 `"ChatPanel"`（或某些子入口未关 `"ChatPanel"`）再进入联机房间，`HideUnderlyingLobbyPanelsBeforeRoom()` 未关闭 `"ChatPanel"`，导致全屏聊天面板直接盖在 `UI_PVPTeamPanel` 之上。
  2. **频道错位导致“发出消息看不见”或误弹“购买小喇叭”**：在 `IsOnlineRoom == true` 期间，原生 `PVPTeamPanelCtrl` 左下角迷你框点击展开时传 `EChatChn.Team` 正常；但若通过任何无参入口打开 `"ChatPanel"`，`FChatPanel::OnShow` 默认执行 `Show(EChatChn.All, EChatChn.World, null)`：
     - 切在 `World` 页签时，`FChatPanel` 激活的是喇叭发送按钮 `btnSendCost`（检查 `BagCache.GetBagWareNum(511)`，无小喇叭道具时点击发送直接弹 `"BuyHornPanel"` 无法发消息）；
     - 切在 `All` / `World` 页签且成功触发 `FChatMgr::SendChatReq` 时，`LanHooks::InterceptSendChatReq`（`LanHooks.cs:431`，虽在 `WemobaPatcher.cs:1022` 注释写着 `when IsOnlineRoom && chn == EChatChn.Team`，但实现未判断 `chn`）将所有频道一律拦截发往 `"room"`，服务端回包在 `OnRoomChatBroadcast`（`LanHooks.cs:773`）固定构造 `info.chn = EChatChn.Team (2)` 调 `mgr.addChatInfo(info, false)`。
- **CIL 根因证明**：
  反汇编 `FChatMgr::addChatInfo(FChatInfo, bool)`（`RVA 0x1388ac`）：
  ```cil
  IL_0015: ldarg.1
  IL_0016: ldfld valuetype EChatChn FChatInfo::chn
  IL_001b: ldc.i4.2          // EChatChn.Team == 2
  IL_001c: beq IL_0031       // <--- Team 频道消息跳过 EChatChn.All 汇总记录！
  IL_0021: ldarg.0
  IL_0022: ldc.i4.0          // EChatChn.All == 0
  IL_0023: call instance class FChatRecord FChatMgr::getOrCreateChatRecord(valuetype EChatChn)
  ```
  原生 `FChatMgr` 明确不把 `EChatChn.Team` 写入 `EChatChn.All` 或 `EChatChn.World`，因此玩家在 `All` / `World` 页签发出的房间消息不会在当前页签显示，误以为发送失败。
- **精确最小修复方案**：
  1. 在 `HideUnderlyingLobbyPanelsBeforeRoom()`（`WemobaLanNativeRoomUI.cs:691` 后）增加 `HideInterfaceIfActiveOnly("ChatPanel");`（退房 `ExitRoomToOriginLobby` `L868` 同步加上，避免房间组队聊天面板残留到大厅）。
  2. 将 `FChatPanel::OnShow` 的后置钩子（或在 `OnChatPanelShowPre` 配合 `InsertBeforeEveryRet`）在 `WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame` 时自动切至组队页签：`panel.Show(EChatChn.Team, EChatChn.Team, null);`，确保在联机房间内打开聊天面板永远落在免喇叭且收发一致的 `EChatChn.Team` 频道。

---

## 三、已复核通过模块与剔除伪阳性清单（逐项 CIL 实锤）

### 1. 去新手引导（BP4）全链路副作用核查 —— **除 [P2-1] 外全部已复核通过**
- **`SysGuiderMgr::Entry -> SignCache::DiablePopActivePanel()` 与大厅入口解锁**（`WemobaPatcher.cs:1602-1611`）：**已复核通过**。CIL 核实 `SignCache::DiablePopActivePanel()` 将 `SignCache.popIndex` 置为 `popPanelList.Count + 1`，使 `SignCache::IsActivePanelStop()` 恒为 `true`，彻底消除了 `EntryUI::OnClickEntry` 因 `popIndex == 0` 死锁导致对战、排位赛、挑战、闯关、竞技场、英雄、背包、宝石、天赋、任务、签到、商城点不开的隐患。
- **`SysGuiderMgr::UpdateSysGuiderData` 末尾覆写 `newGuider = false`**（`WemobaPatcher.cs:1569-1583`）：**已复核通过**。反汇编确认该方法仅有唯一尾部 `ret`（原 `IL_00e4`），所有分支汇合后均先清零 `SysGuiderMgr.newGuider` 再返回，无中途早退漏网分支。
- **39 项 `ShouldBlockNoviceGuideInterface` 拦截名单**（`LanHooks.cs:1061-1115`）：**除 [P2-1] `"Guid_graduation"` 外，其余 38 项全部已复核通过**。逐一比对确认：
  - 绝不误拦 `"MessageBox"`（冷启动 1.2s 开源公告、投降确认、断线重连提示）、`"ResultFrame"` / `"WCGAwardPanel"`（水晶爆炸与投降结算）、`"BattleChat"`（局内聊天输入框）、`"ChatPanel"`（大厅聊天）、`"PVPRoomTips"` / `"UI_PVPTeamPanel"` / `"UI_PVPHeroSelect"`（联机房间与选人）、排位/闯关/挑战/角斗场/签到/任务/背包/宝石/天赋全部合法界面；
  - `"PVPUnlockTalentSkillTips"` 唯一调用点 `BattleServerLogicCtrl::PopupUnlockInfo` -> `WCGAwardPanelCtrl::ShowPanelInfo`（`IL_0d05..IL_0d0a`）返回 `bool` 后立刻被 `pop` 丢弃，拦截后零结算卡死。
- **`BattleChatSwitcher::Awake` 帧 0 `"SysBattleChatGuide"` 剥离**（`WemobaPatcher.cs:1639-1668`）：**已复核通过**。`AssertNoExternalBranchTargetsRange` 校验无外部跳转落入 `Nop` 区间（`IL_0037..IL_0055`），`OpenInputUI` -> `EnableInterface("BattleChat")` 100% 完好保留。
- **`BagPStoneCtrl::<StartPStoneSchemeGuide>::MoveNext` 宝石页弱引导手指剥离**（`WemobaPatcher.cs:1623-1636`）：**已复核通过**。仅令引导协程首帧返回 `false` 结束，宝石镶嵌、方案切换与离线 9 级 / 联机 5 级公平宝石属性（`FindVersusStone` / `ReadVersusStoneScheme`）零影响。
- **`MaskPanelCtrl` / `XiaoShiMei*` / `ListenPVPOperationEx` / `EquipmentHandler` / `BattleTips` 拦截**（`WemobaPatcher.cs:1478-1553, 1615-1621`，`LanHooks.cs:1117-1208`）：**已复核通过**。
  - `Moba.BattleTips` 的 `bubbleTips(3)`、`bubbleColorText(3)`、`bubbleItem(2)`、`ShowScrollText(4)` 经反汇编确认全部为 `public static` 方法，`Ldarg_0` 均为 `string str`，参数索引 100% 匹配；
  - `ShouldBlockTowerTipText` 首段白名单显式放行“开源免费/倒卖/摧毁/攻破/大龙/小龙/第一滴血/双杀~五杀/超神/团灭/投降/托管”，且右上角快捷出装控件 `QuickShopCtrl` / `QuickBuyItem` / `GameShopingPanelCtrl` 本体未受任何 `MaskPanelCtrl` 补丁触碰。

### 2. 21:9 全面屏适配、房间/选人栈与局内战斗 HUD 零回归核查 —— **已复核通过**
- **局内战斗 HUD（`BattleUitls.CurrentBattle != null`）绝对红线核查**：**100% 已复核通过（零回归）**。
  - `OverrideGetSafeInsetRatio()`（`LanHooks.cs:1928-1949`）在 `CurrentBattle != null` 时严格返回原版 `0.04f` 基线；
  - `AdaptNonBattleFullScreenWidget`（`L2038`）、`AdaptNonBattleUIStretch`（`L2157`，进入局内时还会将缓存过的 `UIStretch.relativeSize` 还原为 `origRel`）、`AdaptRankDrawer21x9`（`L2205`）、`AdaptMainMenuTopBar21x9`（`L2221`）、`AdaptMoneyBar21x9`（`L2257`）与 `TickPendingColdStartNotice`（`L3461`）在 `CurrentBattle != null` 时全部短路退出；
  - 局内右侧技能区 1.8% 安全留边（`AdjustBattleRightViewport -> 0.982f`、`AdjustBattleAnchorUnclippedPanel -> 0.964f * Screen.width * halfScale`、`AdjustBattleAnchorCameraPixelRect -> raw.xMax - raw.width * 0.018f`）保持中心 HUD 0px 偏移。
- **二次打开漂移与 `16:9` / `21:9 (3192x1368)` 幂等性核查**：**已复核通过**。
  - `LanHooks._origUiLocalPositions`（`LanHooks.cs:1925, 1951-1972`）与 `WemobaLanNativeRoomUI._roomOrigLocalPosMap` / `_roomOrigWidgetWidthMap`（`WemobaLanNativeRoomUI.cs:35-36, 1185-1209`）均按 `GetInstanceID()` 仅在首次观测时缓存原始局部坐标/宽度，后续每次 `OnShow` / `OnEntryUI` / `RefreshTeamPanel` 均按 `orig + delta` 绝对赋值（非累加 `+=`），16:9 下 `aspect <= 1.85f` 时 `edgeDelta = 0f`、`sideExpand = 0f`、`centerShiftLeft = 0f`，反复开关零漂移；
  - `AdaptNonBattleFullScreenWidget` 刻意不放大背景/遮罩 `BoxCollider`（`LanHooks.cs:2148-2151`），不吞大厅底部与两侧按钮点击；
  - *剔除伪阳性记录*：`PVPRoomTipsCtrl::OnShow` 广播的 `"UI_StartBlur"` 经反汇编 `MobileBlur::Start`（`RVA 0x2d04a0`）核实仅为单次截屏生成模糊贴图 `CaptureBlurTexture()`，全游戏不存在 `"UI_EndBlur"` 引用计数机制，`CloseJoinDialogsIfOpen()` 直接 `DisableInterface("PVPRoomTips")` 绝无模糊残留。
- **进房 / 3D 选人 / 回退栈保护核查**：**除 [P2-2] 非 UI 重置漏清 `regBackImp` 外已复核通过**。
  - 主界面（`curFun == 0`）进房使用 `UIEntryMgr.Instance.Hide()` 而非 `Exit(true)`，不弹出栈底 `MainEntryLogic`；
  - 3D 选人回退房间通过先置 `PickingHeroViaNativeUI = false` + `OnHeroSelectHidden` 延迟标志 `_pendingReturnToRoomPanel`（`WemobaLanNativeRoomUI.cs:155, 2283-2287, 2678-2683`），避免了在 `UIEntryMgr::Exit(true)` 同步回调栈内重入压栈 `0x1d` 被外层误弹出的竞态。

### 3. 大厅世界聊天清理（BP5）、联机聊天钩子（BP3）与 1.2s 冷启动开源公告核查 —— **除 [P1-1] / [P2-3] 外已复核通过**
- **剔除伪阳性 1：`FChatMiniPanel::Update` 与 `FChatPanel::Update` 置空（`SetReturnVoid`）**：**已复核通过**。反汇编 `orig.il` 证实这两个 `Update()` 原生方法体均仅 12 字节（仅调用 `GodxWorldChatLocal::Tick(this.chatMgr)`），无任何滚动条、输入框或消息队列驱动逻辑，置空后彻底消灭每帧假人轮询且 UI 零副作用。
- **剔除伪阳性 2：`SanitizeAndPinNoticeInRecord` 更新 `rec.countWhenBind = rec.chats.Count`**：**已复核通过**。反汇编 `FChatText::BindDataSource` 证实每次绑定均调用 `ResetScrollView()` + `InitDataList()` 重建列表，`countWhenBind` 不会阻断消息刷新。
- **剔除伪阳性 3：离线大厅玩家本人世界频道发言**：**已复核通过**。`GodxWorldChatLocal::TryWorldSend` 仅移除 1 处 `Debug::Log`（栈平衡 `Pop`），离线玩家本人发言生成的 `FChatInfo`（`sender.id = mgr.myPlayerId` 或角色名匹配）被 `IsLocalHumanWorldSender`（`LanHooks.cs:3247-3292`）精准放行，同时绝不触发 `BuildPeople()` / `Emit()` 假人回复。
- **BP5 对联机房间/局内聊天零误杀**：**已复核通过**。`ShouldBlockLobbyWorldBotChat`（`LanHooks.cs:3294-3306`）严格仅过滤 `EChatChn.World` 与 `EChatChn.All` 的非本地假人消息，对联机房间 `EChatChn.Team (2)` 及局内独立的 `BattleChatChannel`（`EChatChn.BattleAlly` / `BattleAll`）完全放行。
- **1.2s 冷启动防倒卖开源公告（`MessageBox`）**：**已复核通过**。由 `_noticeScheduledThisLaunch` / `_noticeShownThisLaunch` 双布尔锁保证单次启动仅弹一次；联机房间或局内战斗中自动跳过；弹出前自动复位 `UICamera.ProhibitUI` 与 `UIInterface.Destroyed / bIsLoadWaiting`；`EnsureOpenSourceNoticeMessageBoxLayout`（`LanHooks.cs:3542-3568`）自动解除 `maxLineCount` 与 `ClampContent` 截断。

### 4. `WemobaHomeBgSwitcher.cs` 与全量 14 组 CIL 补丁健壮性核查 —— **100% 已复核通过**
- **`WemobaHomeBgSwitcher.cs`（`L1-98`）**：**已复核通过**。无任何 `OnGUI` 悬浮窗，单次冷启动锁定 `UI_BG_jgns`（冰雪节默认主题），10 个内置官方 Key 校验严谨，全部 `PlayerPrefs` 读写均有异常保护。
- **`Mono.Cecil` 全量字节码静态验证结果（100% 覆盖）**：

| 静态验证维度 | 扫描范围 | 实测结果 | 结论 |
| :--- | :--- | :--- | :--- |
| **CFG 栈高度平衡与异常块边界校验** | `Assembly-CSharp.dll` 全部 **283** 个被修改方法 | **0 处栈失衡 / 0 处非法 `ret`** | 已复核通过 |
| **CFG 栈高度平衡与分支校验** | `WemobaLanRuntime.dll` 全部 **397** 个运行时方法 | **0 处栈失衡 / 0 处分支异常** | 已复核通过 |
| **短跳转溢出校验（`ExpandShortBranches`）** | 全部修改方法（含 `UIAnchor::Update` 498 条指令等大方法） | **0 处 `*_s` 越界** | 已复核通过 |
| **同方法多钩子叠加指令兼容性** | `MainEntryCtrl::OnShow`（116 ins）、`PVPHeroSelectCtrl::CheckStart`（265 ins）、`LoadingCtrl::OnShow`（157 ins）、`PVCLoadingCtrl::InitPanel`（273 ins）、`IIPSVersionUpdate::EnsureEmbeddedHdResources`（128 ins, `eh=2`） | **指令序列与跳转目标 100% 闭合** | 已复核通过 |
| **`Moba.BattleInputHander::ExecuteMoveHook` 重写** | `WemobaPatcher.cs:2647-2717`（34 ins, `maxstack=3`, 4 局部变量） | **全路径空判完备，按 `input.playerID` 对称路由，栈平衡 0 误差** | 已复核通过 |
| **跨模块泛型 `MethodSpec` 零泄漏红线** | `Assembly-CSharp.dll -> WemobaLanRuntime.dll` 全部 **180** 处跨模块调用 + `WemobaLanRuntime.dll` 内部调用 | **0 处 `GenericInstanceMethod` (`MethodSpec`)** | 已复核通过 |
| **Unity Prefab 字段序列化安全校验** | `PromoteVisibility` 提升为 `public` 的 **874** 个实例字段 | **870 个非序列化字段 100% 标记 `IsNotSerialized`；4 个 `[SerializeField]` 字段 100% 保留未标 `IsNotSerialized`（0 违规）** | 已复核通过 |
| **运行时程序集引用纯净度** | `Assembly-CSharp.dll` & `WemobaLanRuntime.dll` `AssemblyReferences` | **严格锁定 Unity `2.0.5.0`，0 处 `.NET 4.x` 引用** | 已复核通过 |
