# 全链路新手引导、装备推荐大手/蓝圈与水晶攻击弹窗彻底清除审计报告

- **审计底盘**：`game-adventure-v55-merged-a16.apk`（`assets/bin/Data/Managed/Assembly-CSharp.dll`）
- **参考实拍截图**：`wemoba-lan/audits/ref-battle-guide-popups.jpg`
- **隔离原型验证目录**：`/tmp/gemini_remove_guides`（全套 7 阶段编译与 5 道 CIL 静态门禁全绿通过后已彻底删除，工作区 `.cs` / `.ts` / `build.sh` / `.apk` 零改动）

---

## 一、全量 CIL 反汇编精准溯源

### 1.1 病灶总根源：离线/联机账号每局自动挂载 `BattleGuideMgr` 新手引导脚本

每局离线（1v1 / 3v3 / 5v5 / 排位）与联机对战均通过 `MAMI.TransAction::ChangeScene(SceneType.Battle=5, ...)` 广播 `Messenger.Broadcast<int>("PreChangeScene", 5)`。

反汇编 `BattleGuideMgr::PreChangeScene(int sceneType)`（`IL_0000..00ec`）：

```text
IL_0000: call System.Boolean SysGuiderMgr::get_IsGuideDisabled()
IL_0005: brfalse IL_000c
IL_000a: ret
...
IL_0036: ldarg.1
IL_0037: ldc.i4.5                // SceneType == 5 (MobaEntry) 或 6
IL_0038: beq IL_0044
...
IL_0044: ldc.i4.7
IL_0045: call System.Byte SysGuiderMgr::GetBattleGuideDateByIndex(System.Int32)
IL_004a: stloc.1                 // cnt = GetBattleGuideDateByIndex(7)
IL_004b: call MOBAProtocol.PvpAchievementInfoCS Moba.RoleInfoCache::get_PvpAchievementInfo()
IL_0050: stloc.2
IL_0051: ldloc.1
IL_0052: ldc.i4.4
IL_0053: bge IL_008f
IL_0058: ldloc.2
IL_0059: brfalse IL_008f
IL_005e: ldloc.2
IL_005f: ldfld System.UInt32 MOBAProtocol.PvpAchievementInfoCS::dwWinCount
IL_0064: ldloc.2
IL_0065: ldfld System.UInt32 MOBAProtocol.PvpAchievementInfoCS::dwFailCount
IL_006a: add
IL_006b: ldc.i4.4
IL_006c: bge.un IL_008f          // (dwWinCount + dwFailCount) < 4u
IL_0071: ldloc.2
IL_0072: ldfld System.UInt32 MOBAProtocol.PvpAchievementInfoCS::dw5V5Count
IL_0077: brtrue IL_0080
IL_007c: ldc.i4.s 14             // guideId = 14 -> "SkillFlow/Guide/FirstPvPGuide"
IL_007e: br IL_0081
IL_0080: ldc.i4.7                // guideId = 7  -> "SkillFlow/Guide/PvPGuide"
IL_0081: stloc.0
IL_0082: ldarg.0
IL_0083: ldloc.0
IL_0084: call System.Void BattleGuideMgr::PlayGuideById(System.Int32)
```

**触发机理**：
1. `AppMgr.CurrentVersionType != 1`，故原版 `SysGuiderMgr.IsGuideDisabled` 恒为 `false`。
2. 离线/局域网/云服务器联机模式下无官方账号服持久化新手位字节数组（`SysGuiderMgr.GuideData.szData` 每次冷启动归零），且 `RoleInfoCache.PvpAchievementInfo` 的 `dwWinCount`、`dwFailCount`、`dw5V5Count` 恒为 `0`。
3. 因此**每一局正常对战开局都会强制调用 `PlayGuideById(14)`（`FirstPvPGuide`）或 `PlayGuideById(7)`（`PvPGuide`）**（后续分支还会触发 `id=9` `VoiceTips`、`id=10` `SelectEnemyTips`；PVE 闯关还会通过 `BattleGuideMgr::CheckGuideByMainLandID` 触发 `id=1..6`），将 `BattleGuideMgr._isGuideMode` 置为 `true` 并在后台持续驱动 `SkillFlowMgr` 与 `InteractiveHandler`。

---

### 1.2 现象一溯源：右上角推荐装备「巨大蓝色扩散光圈 + 白色发光点击大手」

截图右上角（金币 `390` 购物车左侧的快捷推荐装备槽 `QuickBuyItem`）上的蓝色大光圈与白色发光手指并非 `QuickBuyItem` 本体特效，而是由 `FirstPvPGuide` / `PvPGuide` 挂载的局内弱引导处理器 **`ListenPVPOperationEx`**（以及买装强/弱引导处理器 **`EquipmentHandler` / `ListenBuyEquipment`**）驱动 **`MaskPanelCtrl`**（预制体 `"moba/Prefabs/UI/Guid/battleMaskPanel"`）产生：

1. `ListenPVPOperationEx::Handle(InteractiveData)`（`IL_0034..0060`）注册监听 `"UpdateSpellPoint"` 与 **`"UpdateQuickBuyItem"`**。
2. 当金币足够购买推荐装备时，`QuickShopCtrl` 调用 `QuickBuyItem::ShowItem()` 并广播 `"UpdateQuickBuyItem"`，`ListenPVPOperationEx::UpdateBuyItem(uint, bool)` 递增 `_buyItemNum` 并触发倒计时。
3. `ListenPVPOperationEx::LogicUpdate(long)`（`IL_009f`）调用 **`ListenPVPOperationEx::CheckBuyItem()`**（`IL_001c..01c2`）：

```text
IL_0039: ldstr "gamePlayMobaInfo(Clone)/Panel/LefInfo"
IL_003e: callvirt UnityEngine.Transform UnityEngine.Transform::FindChild(System.String)
...
IL_0058: callvirt !!0[] UnityEngine.GameObject::GetComponentsInChildren<UITexture>()
...      // 找到当前 enabled 的 QuickBuyItem 图标及其 GuideElementCtrl (_elem)
IL_00d5: call MaskPanelCtrl BattleGuideUI::GetMaskPanelCtrl()
IL_00da: stfld MaskPanelCtrl ListenPVPOperationEx::_uiCtrl
...
IL_0155: ldfld MaskPanelCtrl ListenPVPOperationEx::_uiCtrl
IL_015a: ldfld UnityEngine.GameObject MaskPanelCtrl::_taptipsR
IL_015f: ldc.i4.1
IL_0160: callvirt System.Void UnityEngine.GameObject::SetActive(System.Boolean)
...
IL_0181: ldfld GuideElementCtrl ListenPVPOperationEx::_elem
IL_0186: ldfld UnityEngine.GameObject GuideElementCtrl::_pos1
...
IL_0196: ldfld UnityEngine.GameObject MaskPanelCtrl::_taptipsR
...
IL_01a0: call System.Void InteractiveHandler::Hang(UnityEngine.Transform,UnityEngine.Transform)
IL_01a5: ldarg.0
IL_01a6: ldfld GuideElementCtrl ListenPVPOperationEx::_elem
IL_01ab: ldfld UnityEngine.GameObject GuideElementCtrl::_pos1
IL_01b0: ldc.i4.0
IL_01b1: callvirt System.Void UnityEngine.GameObject::SetActive(System.Boolean)
IL_01b6: ldarg.0
IL_01b7: ldfld GuideElementCtrl ListenPVPOperationEx::_elem
IL_01bc: ldfld UnityEngine.GameObject GuideElementCtrl::_pos1
IL_01c1: ldc.i4.1
IL_01c2: callvirt System.Void UnityEngine.GameObject::SetActive(System.Boolean)
```

4. 同类入口 `EquipmentHandler::Handle / SetPosition` 与 `ListenBuyEquipment::Handle` 同样通过 `QuickShopCtrl.inst.QueryShowItem()` 获取 `QuickBuyItem.icon.transform`，同时开启 `MaskPanelCtrl._taptipsR.SetActive(true)`（白色发光大手+点击波纹动画，对应资源 `taptipsR`）与 `MaskPanelCtrl.ShowTapCyclo(true, scale)`（`_tapCyclo` 巨大蓝色扩散光圈）。
5. 此外，`ListenPVPOperationEx` 还在同一循环中弹出技能加点大手（`CheckAddPoint`）、技能释放大手（`TipUseSkill` -> `OpenTip`）以及残血回城文字框+教学语音（`ShowGoHomeTip` -> `"AudioEvent/Voice/New/xinshoucun_34"`）。
6. **本体买装完全独立**：`QuickShopCtrl` 与 `QuickBuyItem`（`ShowItem`、`HideItem`、`SetAttrDescription` 以及点击触发 `MAMI.MobaGameHeroInfo::SendQuickBuyArm`）和 `Moba.GameShopingPanelCtrl` 完全不依赖 `BattleGuideMgr` / `ListenPVPOperationEx` / `MaskPanelCtrl`。封死引导处理器后，右上角快捷装备显示与一键点击购买 100% 原样保留。

---

### 1.3 现象二溯源：水晶/基地攻击弹窗与提示条的 4 条漏网通道

核查现有 `WemobaPatcher.ApplyTowerAiGuardAndTowerTipFilter` 与 `LanHooks.ShouldBlockTowerTipText`，共查出 **4 条漏网通道**：

#### 漏网通道 A：`MobaMiniMap::HitActorDamage` 此前刻意保留了 `ActorType == 6`（基地/水晶）受击与攻击弹窗播报
反汇编 `Moba.MobaMiniMap::HitActorDamage(HitInfo)`（`IL_0147..02cc`）：
- `IL_0114..0137`：小地图防御信号点 `MobaMiniMap::_AddSignalPoint(2, pos.x, pos.z, sign, false)` 在 `IL_0147` **之前**独立执行。
- `IL_0171..01c4`（我方防御塔 `ActorType == 5`）：`BattleTips.bubbleTips("我方防御塔正在被攻击", 0, 0)` + `duanyu16`（此前已 NOP）。
- **`IL_01c9..021c`（我方水晶/基地 `ActorType == 6` — 此前未屏蔽！）**：
  ```text
  IL_01f1: ldstr "我方基地正在被攻击"
  IL_01f6: stloc.s V_7
  IL_01f8: ldloc.s V_7
  IL_01fa: ldc.i4.0
  IL_01fb: ldc.i4.0
  IL_01fc: call System.Void Moba.BattleTips::bubbleTips(System.String,System.Int32,System.Int32)
  IL_0201: call FmodMgr FmodMgr::get_Instance()
  IL_0206: ldstr "AudioEvent/Voice/Notice/duanyu20"
  IL_020b: ldc.i4.0
  IL_020c: callvirt System.Void FmodMgr::OneSoundPlay(System.String,System.Boolean)
  ```
- `IL_0221..0274`（敌方防御塔 `ActorType == 5`）：`BattleTips.bubbleTips("正在攻击敌方防御塔", 3, 0)` + `duanyu17`（此前已 NOP）。
- **`IL_0279..02cc`（攻击敌方水晶/基地 `ActorType == 6` — 此前未屏蔽！）**：
  ```text
  IL_02a1: ldstr "正在攻击敌方基地"
  IL_02a6: stloc.s V_9
  IL_02a8: ldloc.s V_9
  IL_02aa: ldc.i4.3
  IL_02ab: ldc.i4.0
  IL_02ac: call System.Void Moba.BattleTips::bubbleTips(System.String,System.Int32,System.Int32)
  IL_02b1: call FmodMgr FmodMgr::get_Instance()
  IL_02b6: ldstr "AudioEvent/Voice/Notice/duanyu21"
  IL_02bb: ldc.i4.0
  IL_02bc: callvirt System.Void FmodMgr::OneSoundPlay(System.String,System.Boolean)
  ```
- 注意 `BattleTips::bubbleTips(str, type, roleID=0)` 在 `roleID == 0` 时（`IL_00a4..00ab`）会自动加载默认头像 ID `2221`（女导师头像气泡横幅）弹出在屏幕上方！玩家每次普攻或小兵摸到敌方水晶、或我方水晶受击时，都会反复弹出带头像的气泡弹窗与 `duanyu20/21` 语音。
- 与此同时，真正重要的推塔播报位于 `MobaMiniMap::OnActorDead`（`duanyu18` `"我方防御塔被摧毁"`、`duanyu19` `"敌方防御塔已摧毁"`），大龙播报位于 `MobaMiniMap::KillDragonTips / DragonEnterBattle`（`duanyu13/14/15` `"黑天魔王已加入战场"`），与 `HitActorDamage` 完全分离。

#### 漏网通道 B：`LanHooks.ShouldBlockTowerTipText` 首行写死仅匹配 `"防御塔"`
原 `LanHooks.cs`：
```csharp
if (txt.IndexOf("防御塔") < 0)
{
    return false;
}
```
任何包含 `"水晶"`、`"基地"`、`"大本营"`、`"推荐装备"`、`"点击购买"`、`"点击加点"`、`"血量过低"`、`"点击回城"` 而不含 `"防御塔"` 三字的教学弹窗与提示条全部被直接放行。

#### 漏网通道 C：`BattleGuideMgr::ShowDialog / ShowImageDialog / ShowPrefabDialog` 暂停玩家与空文本预制体绕过
反汇编 `BattleGuideMgr` 的 3 个弹窗入口（由 `FirstPvPGuide` / `PvPGuide` 中的 `BattleDialogNode`、`BattleImageDialogNode`、`BattlePrafabDialogNode` 广播 `"ShowDialog"` / `"ShowImageDialog"` / `"ShowPrefabDialog"` 触发）：
1. `BattleGuideMgr::ShowDialog(ShowDialogParam)` 与 `ShowImageDialog(ShowDialogParam)` 在调用 `BattleGuideUI::ShowDialog` **之前**（`IL_0000..000c`）先执行 `if (!tempParam.noResponse) this.MainPlayerPause();`，并在之后执行 `this.PlaySound(tempParam.voice, true)`。原先只拦截 `BattleGuideUI::ShowDialog` 会导致人物被暂停或教学语音照常播放。
2. `BattleGuideMgr::ShowDialog(string voice, bool noResponse, string prefab)`（对应 `"ShowPrefabDialog"`）将 `content` 和 `title` 全部赋为 `string.Empty`、仅设置 `prefab` 字段，导致基于 `content/title` 文本匹配的 `ShouldBlockGuideTowerDialogParam` 恒返回 `false`，预制体教学大弹窗 100% 漏网。

#### 漏网通道 D：`TipsGuideHandler` 与 `BattleGuideAimTip` 直接操作 `MaskPanelCtrl` 绕过 `BattleGuideUI::ShowDialog`
`TipsGuideHandler::Handle` 与 `Moba.Skill.BattleGuideAimTip::OnStart` 完全不经过 `BattleGuideUI::ShowDialog`，而是直接调用 `BattleGuideUI.GetMaskPanelCtrl()`，激活 `MaskPanelCtrl._tipBGRed` / `_tipBGGreen` / `_tipLable` / `_rightTipBGRed` / `_rightTipBGGreen` / `_rightTipLable` 红绿警示教学条。

---

### 1.4 最高优先级全范围扩展：全游戏局外与跨场景所有新手弹窗/弱引导手指全景排查

对 `Assembly-CSharp.dll` 全量类型与全部 `UIManager::EnableInterface` 调用点进行穷举扫描后，查明局外与跨场景全部新手引导入口及两处关键反常陷阱：

1. **`SysGuiderMgr` 全局新手引导系统（28 个 `Sys*Guider*` 强制/非强制手指遮罩面板 + `"XiaoShiMeiGuide"` + `"Guid_graduation"`）**：
   - `SysGuiderMgr::.cctor()` 默认置 `newGuider = true`；`UpdateSysGuiderData()` 在离线 `szData[4] == 0` 时同样置 `newGuider = true`。
   - `TransAction::EndLoadMenuScene()` 调用 `SysGuiderMgr::PVPMobaGuider()`，当无 28 号英雄服务端数据时直接 `EnableInterface("XiaoShiMeiGuide", ...)` 弹出小师妹全屏教学对话框并播放 `"AudioEvent/Voice/New/buchong_jiaoxue02"`，关闭后回调 `OnPVPGuideDialogClosed()` 强拉教学局。
   - `UIEntryMgr::Entry` / `BackCtrl::Back` 调用 `SysGuiderMgr::Entry(UIEntryFun)` -> `NewSysGuiderHandle`，按界面弹出 `SysPVPGuiderFor5v5`、`SysTallentSkillGuider`、`SysTaskGuider`、`SysPVPRepeatGuider`、`SysPVPStoneGuider`、`SysPVPStoneGuider2`、`SysAdwanceSchollGuider`、`SysPVPSchollGuider`、`SysGraduationGuider`、`SysSettingGuider`、`SysPVEHeroGuider`、`SysPVPHeroGuider`、`SysPVEChapterGuider`、`SysHeroUpgradeGuider`、`SysEquipmentUpgradeGuider`、`SysHeroCallGuider`、`SysAsynArenaGuide`。
   - **关键陷阱 1（必须同步修正）**：反汇编 `SysGuiderMgr::IsSysGuiderFinish(SysGuideFlag)`（`IL_0000..0030`）发现原版代码写反了分支——当 `IsGuideDisabled == true` 时，`IL_0005: brtrue IL_002f` 竟返回 **`false`（未完成）**！若只改 `get_IsGuideDisabled() -> true` 而不把 `IsSysGuiderFinish` 一并改为 `true`，依赖 `IsSysGuiderFinish` 的主菜单/任务页签分支会误判新手未完成。因此必须同时令 `get_IsGuideDisabled() -> true`、`IsSysGuiderFinish() -> true`、`GetBattleGuideDateByIndex() -> 1`、`GetSysguiderDataByIndex() -> 1`、`newGuider = false`、`get_IsBlocking() -> false`。
2. **`XiaoShiMeiPromptTaskManager` / `XiaoShiMeiPromptTaskCtrl`（大厅与各界面小师妹定时气泡+语音提示）**：
   - **关键陷阱 2（必须独立封死）**：反汇编 `XiaoShiMeiPromptTaskManager::Update(float)`（`IL_0000..0016`）发现：
     ```text
     IL_0000: call System.Boolean SysGuiderMgr::get_IsGuideDisabled()
     IL_0005: brtrue IL_0016     // IsGuideDisabled == true 时反而跳进 IL_0016 开始运行小师妹提示任务！
     IL_000a: ldc.i4.8
     IL_000b: call System.Byte SysGuiderMgr::GetBattleGuideDateByIndex(System.Int32)
     IL_0010: brtrue IL_0016     // GetBattleGuideDateByIndex(8) != 0 时同样运行！
     IL_0015: ret
     ```
     也就是说，当基础引导标记完成后，小师妹定时气泡系统反而会被激活！必须独立将 `XiaoShiMeiPromptTaskManager::Update`、`XiaoShiMeiPromptTaskCtrl::Update`、`TaskNodeStartCallback`、`PlaySound` 全部置为空返回 `ret`（`XiaoShiMeiPromptTaskCtrl::Start` 原生已将 `m_XiaoShiMeiPromptPos` 设为 `SetActive(false)`，封死 `Update` 与回调后永远保持隐藏）。
3. **独立于 `SysGuiderMgr` 的散落新手弹窗与手指**：
   - **`BagPStoneCtrl::UpdateContainer` -> `StartPStoneSchemeGuide()`**：背包宝石页在 `RedDotData(26)` 触发时启动协程 `<StartPStoneSchemeGuide>c__Iterator33`，直接实例化 `ClickPStoneSchemeHandler` 弹出大手遮罩。将其 `MoveNext()` 置为 `ldc.i4.0; ret` 即可彻底消除，不影响宝石背包渲染与红点清理。
   - **`BattleChatSwitcher::Awake()`**：局内聊天开关在 `!inRoom && !PlayerPrefs.HasKey("BattleChatGuidePopup")` 时调用 `EnableInterface("SysBattleChatGuide", ...)` 弹出聊天教学覆盖层。需在 `Awake` 中直接 NOP 掉 `"SysBattleChatGuide"` 块，并在 `EnsureBootstrap` 中写入 `BattleChatGuidePopup=1` 与 `DeathReplayGuidePopup=1`（点击聊天按钮触发的 `OpenInputUI -> EnableInterface("BattleChat")` 100% 保留）。
   - **首次进入功能弹窗与结算手指**：
     - `MainEntryCtrl::OnAllActivePanelClosed` -> `"PVP5v5MaxOpenTips"`（被 `IsGuideDisabled == true` + `GetSysguiderDataByIndex(59) == 1` + `UIManager` 防火墙三重拦截）；
     - `PVPSystemCtrl::CheckQualifying` -> `"PVPQualifyingOpentips"`（被 `GetSysguiderDataByIndex(49) == 1` + `UIManager` 防火墙双重拦截）；
     - `TaskPanelCtrl::OnShow` -> `"NewTaskTips"`（被 `IsGuideDisabled == true` + `GetSysguiderDataByIndex(60) == 1` + `UIManager` 防火墙三重拦截）；
     - `PVPStonePanelCtrl::Awake` -> `"SysPVPStoneGuideStep3"`（被 `IsGuideDisabled == true` + `GetSysguiderDataByIndex(63) == 1` + `UIManager` 防火墙三重拦截）；
     - `SystemSetingsCtrl::OnShow` -> 首次 UI 模式弹窗 `ShowPromptMessageBox(1619)`（被 `GetSysguiderDataByIndex(56) == 1` 拦截）；
     - `PVEResultWinCtrl::OnShowCorpLvUpPanel` -> `"Chapter36GuidePanel"`（被 `UIManager` 防火墙精准拦截，同方法的 `"RoleCorpsLevelUpPanel"` 升级面板正常保留）；
     - `ResultFrameCtrl::OnShow` -> 结算界面“继续/分享”按钮上的新手引导手指 `confirmGuide` / `shareGuide`（被 `IsGuideDisabled == true` + `newGuider == false` + `GetSysguiderDataByIndex(57/51) == 1` 彻底跳过，结算面板与继续按钮功能 100% 正常）。

---

## 二、零误伤边界核验矩阵

| 保护对象（严禁误伤） | 实际调用链路 | 本补丁影响评估 |
| :--- | :--- | :--- |
| **开源免费防倒卖冷启动公告** | `LanHooks::TickPendingColdStartNotice` -> `MessageBox.Show(..., "开源免费声明", ...)` -> `EnableInterface("MessageBox")` + `FChatMgr::addSystemChatInfo` | **零影响**：`"MessageBox"` 不在 39 个新手引导黑名单内；`ShouldBlockTowerTipText` 首行白名单显式放行 `"开源免费"` / `"倒卖"`。 |
| **右上角快捷推荐买装 & 局内商店** | `QuickShopCtrl` -> `QuickBuyItem::ShowItem` -> 点击触发 `MobaGameHeroInfo::SendQuickBuyArm`；商店 `GameShopingPanelCtrl::_Buy/_Sell/_BuyAttr` | **零影响**：`QuickShopCtrl`、`QuickBuyItem`、`GameShopingPanelCtrl` 零指令改动；仅封死外部叠加手指/蓝圈的 `ListenPVPOperationEx` / `EquipmentHandler` / `ListenBuyEquipment` / `MaskPanelCtrl`。 |
| **技能升级加点按钮** | `PlaySkill::ClickAddLevel` | **零影响**：仅封死叠加引导手指的 `ListenPVPOperationEx::CheckAddPoint`，加点 `+` 号显隐与点击逻辑零改动。 |
| **击杀 / 连杀 / 团灭 / 一血播报** | 击杀横幅系统及 `BattleTips` | **零影响**：`ShouldBlockTowerTipText` 首行白名单显式放行 `"击败"` / `"击杀"` / `"第一滴血"` / `"双杀"` / `"三杀"` / `"四杀"` / `"五杀"` / `"超神"` / `"团灭"`。 |
| **推塔摧毁 & 黑天魔王（大龙）播报** | `MobaMiniMap::OnActorDead`（`duanyu18/19` `"我方防御塔被摧毁"` / `"敌方防御塔已摧毁"`）、`KillDragonTips` / `DragonEnterBattle`（`duanyu13/14/15` `"黑天魔王已加入战场"`） | **零影响**：`HitActorDamage` 仅精确 NOP `duanyu16/17/20/21` 四个受击刷屏块，编译期后验断言确认 `duanyu18=True`、`duanyu19=True`、`duanyu15=True`、小地图信号点 `_AddSignalPoint=True`。 |
| **队友快捷信号 / 局内与房间聊天** | `MobaMiniMap::AddPlayerSignal` -> `BattleTips::bubbleSignal`；房间聊天 `FChatMgr` / `"ChatPanel"`；局内聊天 `BattleChatSwitcher::OpenInputUI` -> `"BattleChat"` | **零影响**：`bubbleSignal` 未挂载任何拦截；仅剥离 `BattleChatSwitcher::Awake` 的 `"SysBattleChatGuide"` 引导层，`"BattleChat"` 与 `"ChatPanel"` 100% 放行。 |
| **结算面板 / 死亡回放 / 断线重连提示** | `"ResultFrame"`、`"BattleResultEfxWin/Lose"`、`"PVPMVPepanel"`、`"DieFrame"`、`GCPConnect::ShowReconnectMsg` -> `"MessageBox"`、投降/托管提示 | **零影响**：全部正常放行，且消除了结算按钮上的 `confirmGuide` / `shareGuide` 遮挡手指，解锁全部 1..101 随机头像与主界面对战入口。 |
| **玩家主动长按 `?` 属性说明浮窗** | `ShowTipsPromptCtrl::OnPress` -> `TipsPromptBoxMgr::ShowTipsByTipsPromptBoxID` | **零影响**：保留玩家主动按住查看的说明浮窗及点击打开的 `"RulePanel"` / `"PVPMapIntroduce"` / `"PVPTalentSkillTips"`。 |

---

## 三、精确可合入代码（基于当前最新 `LanHooks.cs` 与 `WemobaPatcher.cs`）

> 说明：本方案完全复用现有 `PromoteVisibility` 已公开的类型（`Moba.BattleTower`、`Moba.MobaMiniMap`、`Moba.BattleTips`、`BattleGuideUI`、`MAMI.UIManager`），**无需在 `PromoteVisibility` 中新增任何类型**，零序列化副作用、零跨模块泛型 `MethodSpec`。

### 3.1 `wemoba-lan/client-patch/runtime/LanHooks.cs` 合入代码块

#### （1）在 `EnsureBootstrap()` 中调用 `EnsureNoviceGuidePlayerPrefsSealed()`

将 `EnsureBootstrap()` 中的：
```csharp
                SanitizeLegacyHero38MagicSkinPref();
                WemobaLanRoomOverlay.EnsureCreated();
```
替换为：
```csharp
                SanitizeLegacyHero38MagicSkinPref();
                EnsureNoviceGuidePlayerPrefsSealed();
                WemobaLanRoomOverlay.EnsureCreated();
```
并在 `SanitizeLegacyHero38MagicSkinPref()` 上方新增：
```csharp
        private static void EnsureNoviceGuidePlayerPrefsSealed()
        {
            try
            {
                bool dirty = false;
                if (!PlayerPrefs.HasKey("BattleChatGuidePopup"))
                {
                    PlayerPrefs.SetInt("BattleChatGuidePopup", 1);
                    dirty = true;
                }
                if (!PlayerPrefs.HasKey("DeathReplayGuidePopup"))
                {
                    PlayerPrefs.SetInt("DeathReplayGuidePopup", 1);
                    dirty = true;
                }
                if (dirty)
                {
                    PlayerPrefs.Save();
                }
            }
            catch
            {
            }
        }
```

#### （2）替换 `ShouldBlockTowerTipText`、`ShouldBlockGuideTowerDialog`、`ShouldBlockGuideTowerDialogParam` 并新增 `ShouldBlockNoviceGuideInterface`

将 `LanHooks.cs` 中的 `ShouldBlockTowerTipText` / `ShouldBlockGuideTowerDialog` / `ShouldBlockGuideTowerDialogParam` 三段整体替换为：

```csharp
        public static bool ShouldBlockNoviceGuideInterface(string uiName)
        {
            if (string.IsNullOrEmpty(uiName))
            {
                return false;
            }
            switch (uiName)
            {
                case "WelcomeNewPlayer":
                case "XiaoShiMeiGuide":
                case "SysBattleChatGuide":
                case "BattleGuide":
                case "Guid_graduation":
                case "Guid_pve_award":
                case "Chapter36GuidePanel":
                case "PVP5v5MaxOpenTips":
                case "PVPQualifyingOpentips":
                case "NewTaskTips":
                case "PVPUnlockTalentSkillTips":
                case "SysPVPRepeaterGuider":
                case "SysPVPRepeaterGuiderStep2":
                case "SysPVPRepeaterGuiderStatics":
                case "SysPVPHeroGuideStep1":
                case "SysPVPHeroGuideStep2":
                case "SysPVEGuiderStep1":
                case "SysPVEGuiderStep2":
                case "SysPVEGuiderStep3":
                case "SysHeroListGuider":
                case "SysHeroInfoGuider":
                case "SysEquipmentGuider":
                case "SysHeroCallGuider":
                case "SysPVPSchoolGuiderStep1":
                case "SysPVPSchoolGuiderStep2":
                case "SysSettingGuider":
                case "SysPVPForceGuiderStep1":
                case "SysPVPForceGuiderStep2":
                case "SysPVPForceGuiderStep3":
                case "SysTalentSkillGuideStep1":
                case "SysTalentSkillGuideStep2":
                case "SysTaskGuideStep1":
                case "SysTaskGuideStep2":
                case "SysPVPAdwanceGuiderStep1":
                case "SysPVPAdwanceGuiderStep2":
                case "SysPVPAdwanceGuiderStep3":
                case "SysAsynArenaGuideStep1":
                case "SysAsynArenaGuideStep2":
                case "SysPVPStoneGuideStep1":
                case "SysPVPStoneGuideStep2":
                case "SysPVPStoneGuideStep3":
                case "SysPVPStoneGuideStep4":
                    return true;
                default:
                    return false;
            }
        }

        public static bool ShouldBlockTowerTipText(string txt)
        {
            if (string.IsNullOrEmpty(txt))
            {
                return false;
            }
            // Strictly preserve open-source anti-resale notice, tower/base-destroyed, dragon, kill & multi-kill, surrender & AFK notices
            if (txt.IndexOf("开源免费") >= 0 ||
                txt.IndexOf("倒卖") >= 0 ||
                txt.IndexOf("摧毁") >= 0 ||
                txt.IndexOf("攻破") >= 0 ||
                txt.IndexOf("击破") >= 0 ||
                txt.IndexOf("击毁") >= 0 ||
                txt.IndexOf("黑天魔王") >= 0 ||
                txt.IndexOf("加入战场") >= 0 ||
                txt.IndexOf("大龙") >= 0 ||
                txt.IndexOf("小龙") >= 0 ||
                txt.IndexOf("巨龙") >= 0 ||
                txt.IndexOf("击败") >= 0 ||
                txt.IndexOf("击杀") >= 0 ||
                txt.IndexOf("第一滴血") >= 0 ||
                txt.IndexOf("双杀") >= 0 ||
                txt.IndexOf("三杀") >= 0 ||
                txt.IndexOf("四杀") >= 0 ||
                txt.IndexOf("五杀") >= 0 ||
                txt.IndexOf("超神") >= 0 ||
                txt.IndexOf("团灭") >= 0 ||
                txt.IndexOf("投降") >= 0 ||
                txt.IndexOf("托管") >= 0)
            {
                return false;
            }
            bool hasBuildingSubject =
                txt.IndexOf("防御塔") >= 0 ||
                txt.IndexOf("水晶") >= 0 ||
                txt.IndexOf("基地") >= 0 ||
                txt.IndexOf("大本营") >= 0;
            if (hasBuildingSubject)
            {
                if (txt.IndexOf("正在被攻击") >= 0 ||
                    txt.IndexOf("正在攻击") >= 0 ||
                    txt.IndexOf("受到攻击") >= 0 ||
                    txt.IndexOf("遭受攻击") >= 0 ||
                    txt.IndexOf("承受伤害") >= 0 ||
                    txt.IndexOf("小兵") >= 0 ||
                    txt.IndexOf("攻击提示") >= 0 ||
                    txt.IndexOf("提示") >= 0 ||
                    txt.IndexOf("提升") >= 0 ||
                    txt.IndexOf("小心") >= 0 ||
                    txt.IndexOf("离开") >= 0 ||
                    txt.IndexOf("撤离") >= 0 ||
                    txt.IndexOf("锁定") >= 0 ||
                    txt.IndexOf("攻击范围") >= 0 ||
                    txt.IndexOf("警戒") >= 0 ||
                    txt.IndexOf("伤害递增") >= 0 ||
                    txt.IndexOf("连续攻击") >= 0 ||
                    txt.IndexOf("保护") >= 0)
                {
                    return true;
                }
            }
            if (txt.IndexOf("推荐装备") >= 0 ||
                txt.IndexOf("购买装备") >= 0 ||
                txt.IndexOf("点击购买") >= 0 ||
                txt.IndexOf("快捷购买") >= 0 ||
                txt.IndexOf("点击加点") >= 0 ||
                txt.IndexOf("升级技能") >= 0 ||
                txt.IndexOf("学习技能") >= 0 ||
                txt.IndexOf("技能加点") >= 0 ||
                txt.IndexOf("生命值过低") >= 0 ||
                txt.IndexOf("血量过低") >= 0 ||
                txt.IndexOf("点击回城") >= 0 ||
                txt.IndexOf("回城恢复") >= 0 ||
                txt.IndexOf("新手引导") >= 0 ||
                txt.IndexOf("新手教学") >= 0)
            {
                return true;
            }
            return false;
        }

        public static bool ShouldBlockGuideTowerDialog(string content, string title)
        {
            return true;
        }

        public static bool ShouldBlockGuideTowerDialogParam(BattleGuideUI.ShowDialogParam param)
        {
            return true;
        }
```

---

### 3.2 `wemoba-lan/client-patch/patcher/WemobaPatcher.cs` 合入代码块

将 `WemobaPatcher.cs` 中的 `ApplyTowerAiGuardAndTowerTipFilter(ModuleDefinition mod, TypeDefinition hooksType)` 整体替换为以下实现（保留 `RunApply` 调用签名不变，无缝兼容现有流水线）：

```csharp
        private static void SetReturnVoid(MethodDefinition md)
        {
            md.Body.Variables.Clear();
            md.Body.ExceptionHandlers.Clear();
            md.Body.InitLocals = false;
            md.Body.Instructions.Clear();
            md.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
        }

        private static void ApplyTowerAiGuardAndTowerTipFilter(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // 1. BattleTower::Init(7) & BattleTower::InitOnStart(0) -> LanHooks::EnsureTowerAiReady(BattleTower)
            TypeDefinition towerType = RequireType(mod, "Moba.BattleTower");
            MethodReference ensureTowerAi = ImportHook(mod, hooksType, "EnsureTowerAiReady", 1);
            InsertBeforeEveryRet(RequireMethod(towerType, "Init", 7), ensureTowerAi, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });
            InsertBeforeEveryRet(RequireMethod(towerType, "InitOnStart", 0), ensureTowerAi, il => new Instruction[] { il.Create(OpCodes.Ldarg_0) });

            // 2. Mute ALL 4 building-hit bubbleTips & voice spam blocks in MobaMiniMap::HitActorDamage:
            //    - duanyu16 ("我方防御塔正在被攻击") & duanyu17 ("正在攻击敌方防御塔")
            //    - duanyu20 ("我方基地正在被攻击")   & duanyu21 ("正在攻击敌方基地")
            //    Preserves _AddSignalPoint minimap defense ping, OnActorDead tower-destroyed (duanyu18/19), and DragonEnterBattle (duanyu15)!
            MethodDefinition hitDmgMd = RequireMethod(RequireType(mod, "Moba.MobaMiniMap"), "HitActorDamage", 1);
            ExpandShortBranches(hitDmgMd.Body);
            var hIns = hitDmgMd.Body.Instructions;
            int mutedBuildingBlocks = 0;
            for (int i = 5; i + 2 < hIns.Count; i++)
            {
                if (hIns[i].OpCode == OpCodes.Ldstr)
                {
                    string s = hIns[i].Operand as string;
                    if (s == "AudioEvent/Voice/Notice/duanyu16" ||
                        s == "AudioEvent/Voice/Notice/duanyu17" ||
                        s == "AudioEvent/Voice/Notice/duanyu20" ||
                        s == "AudioEvent/Voice/Notice/duanyu21")
                    {
                        MethodReference tipCall = hIns[i - 2].Operand as MethodReference;
                        MethodReference sndCall = hIns[i + 2].Operand as MethodReference;
                        if (tipCall == null || tipCall.Name != "bubbleTips" || sndCall == null || sndCall.Name != "OneSoundPlay")
                        {
                            throw new InvalidOperationException("Unexpected IL pattern around " + s + " in MobaMiniMap::HitActorDamage");
                        }
                        AssertNoExternalBranchTargetsRange(hitDmgMd, i - 5, i + 2);
                        for (int k = i - 5; k <= i + 2; k++)
                        {
                            hIns[k].OpCode = OpCodes.Nop;
                            hIns[k].Operand = null;
                        }
                        mutedBuildingBlocks++;
                    }
                }
            }
            if (mutedBuildingBlocks != 4)
            {
                throw new InvalidOperationException("Expected 4 tower/base-attack notice blocks (duanyu16/17/20/21) in MobaMiniMap::HitActorDamage, muted " + mutedBuildingBlocks);
            }

            // 3. Intercept BattleTips::bubbleTips / bubbleColorText / bubbleItem / ShowScrollText for tower/crystal/novice prompts
            //    (strictly preserves all tower-destroyed, dragon, kill/multi-kill & open-source notices!)
            TypeDefinition tipsType = RequireType(mod, "Moba.BattleTips");
            MethodReference blockTowerTip = ImportHook(mod, hooksType, "ShouldBlockTowerTipText", 1);
            PrependBoolInterceptVoid(RequireMethod(tipsType, "bubbleTips", 3), blockTowerTip, Instruction.Create(OpCodes.Ldarg_0));
            PrependBoolInterceptVoid(RequireMethod(tipsType, "bubbleColorText", 3), blockTowerTip, Instruction.Create(OpCodes.Ldarg_0));
            PrependBoolInterceptVoid(RequireMethod(tipsType, "bubbleItem", 2), blockTowerTip, Instruction.Create(OpCodes.Ldarg_0));
            PrependBoolInterceptVoid(RequireMethod(tipsType, "ShowScrollText", 4), blockTowerTip, Instruction.Create(OpCodes.Ldarg_0));

            // 4. Root-seal in-battle BattleGuideMgr auto-launch (FirstPvPGuide=14, PvPGuide=7, VoiceTips=9, SelectEnemyTips=10, PVE=1..6)
            //    and eliminate MainPlayerPause + dialog/voice popups across BattleGuideMgr / BattleGuideUI / BattleDialogCtrl.
            TypeDefinition bgMgrType = RequireType(mod, "BattleGuideMgr");
            SetReturnVoid(RequireMethod(bgMgrType, "PreChangeScene", 1));
            SetReturnVoid(RequireMethod(bgMgrType, "CheckGuideByMainLandID", 1));
            SetReturnVoid(RequireMethod(bgMgrType, "PlayGuideById", 1));
            SetReturnVoid(RequireMethod(bgMgrType, "UIInteractive", 1));
            SetReturnVoid(RequireMethod(bgMgrType, "ShowDialog", 1));
            SetReturnVoid(RequireMethod(bgMgrType, "ShowImageDialog", 1));
            SetReturnVoid(RequireMethod(bgMgrType, "ShowDialog", 3));
            SetReturnVoid(RequireMethod(bgMgrType, "ShowBuityful", 1));
            SetReturnConstInt(RequireMethod(bgMgrType, "IsGuide", 0), 0);

            TypeDefinition guideUiType = RequireType(mod, "BattleGuideUI");
            SetReturnVoid(RequireMethod(guideUiType, "ShowDialog", 9));
            SetReturnVoid(RequireMethod(guideUiType, "ShowDialog", 1));
            SetReturnVoid(RequireMethod(guideUiType, "ShowBuityful", 0));

            TypeDefinition dialogCtrlType = RequireType(mod, "BattleDialogCtrl");
            SetReturnVoid(RequireMethod(dialogCtrlType, "ShowDialog", 1));
            SetReturnVoid(RequireMethod(dialogCtrlType, "ShowDialog", 7));
            SetReturnVoid(RequireMethod(dialogCtrlType, "ShowImageDialog", 5));
            SetReturnVoid(RequireMethod(dialogCtrlType, "ShowPrefabDialog", 2));
            SetReturnVoid(RequireMethod(dialogCtrlType, "ShowSubtitle", 4));
            SetReturnVoid(RequireMethod(dialogCtrlType, "ShowTopSubtitle", 2));
            SetReturnVoid(RequireMethod(dialogCtrlType, "ShowBuityful", 0));

            // 5. Belt-and-suspenders seal on Top-Right QuickBuyItem Blue Halo + White Glowing Hand (MaskPanelCtrl._taptipsR / _tapCyclo)
            //    and all in-battle weak-guide operation handlers (QuickShopCtrl / QuickBuyItem / GameShopingPanelCtrl 100% untouched!).
            TypeDefinition listenPvpOpType = RequireType(mod, "ListenPVPOperationEx");
            SetReturnVoid(RequireMethod(listenPvpOpType, "Handle", 1));
            SetReturnVoid(RequireMethod(listenPvpOpType, "LogicUpdate", 1));
            SetReturnConstInt(RequireMethod(listenPvpOpType, "CheckBuyItem", 0), 0);
            SetReturnConstInt(RequireMethod(listenPvpOpType, "CheckAddPoint", 0), 0);
            SetReturnVoid(RequireMethod(listenPvpOpType, "ShowGoHomeTip", 0));
            SetReturnVoid(RequireMethod(listenPvpOpType, "OpenTip", 3));

            TypeDefinition equipHandlerType = RequireType(mod, "EquipmentHandler");
            SetReturnVoid(RequireMethod(equipHandlerType, "Handle", 1));
            SetReturnVoid(RequireMethod(equipHandlerType, "SetPosition", 0));
            SetReturnVoid(RequireMethod(equipHandlerType, "LogicUpdate", 1));

            SetReturnVoid(RequireMethod(RequireType(mod, "ListenBuyEquipment"), "Handle", 1));
            SetReturnVoid(RequireMethod(RequireType(mod, "TipsGuideHandler"), "Handle", 1));
            SetReturnVoid(RequireMethod(RequireType(mod, "HandsGuideIntroduce"), "Update", 0));

            TypeDefinition maskCtrlType = RequireType(mod, "MaskPanelCtrl");
            SetReturnVoid(RequireMethod(maskCtrlType, "ShowTapCyclo", 2));
            SetReturnVoid(RequireMethod(maskCtrlType, "ShowMaskPanel", 3));
            SetReturnVoid(RequireMethod(maskCtrlType, "ShowTakePos", 1));
            SetReturnVoid(RequireMethod(maskCtrlType, "ShowOpTitleLB", 2));
            SetReturnVoid(RequireMethod(maskCtrlType, "ShowOpTitleRB", 1));
            SetReturnVoid(RequireMethod(maskCtrlType, "TapTweenMoveTo", 2));
            SetReturnVoid(RequireMethod(maskCtrlType, "TapTweenMoveToAndTap", 2));
            int maskedOpTitleOverloads = 0;
            foreach (MethodDefinition md in maskCtrlType.Methods)
            {
                if (md.Name == "ShowOpTitle" && md.Parameters.Count == 2)
                {
                    SetReturnVoid(md);
                    maskedOpTitleOverloads++;
                }
            }
            if (maskedOpTitleOverloads != 2)
            {
                throw new InvalidOperationException("Expected 2 MaskPanelCtrl::ShowOpTitle/2 overloads, patched " + maskedOpTitleOverloads);
            }

            // 6. Out-of-battle & global novice guide root seal (SysGuiderMgr + XiaoShiMeiPrompt* + BagPStoneCtrl + BattleChatSwitcher + UIManager firewall)
            TypeDefinition sysGuiderType = RequireType(mod, "SysGuiderMgr");
            FieldDefinition newGuiderFd = RequireField(sysGuiderType, "newGuider");
            {
                MethodDefinition sgCctor = RequireMethod(sysGuiderType, ".cctor", 0);
                sgCctor.Body.Variables.Clear();
                sgCctor.Body.ExceptionHandlers.Clear();
                sgCctor.Body.InitLocals = false;
                sgCctor.Body.Instructions.Clear();
                ILProcessor cil = sgCctor.Body.GetILProcessor();
                cil.Append(cil.Create(OpCodes.Ldc_I4_0));
                cil.Append(cil.Create(OpCodes.Stsfld, newGuiderFd));
                cil.Append(cil.Create(OpCodes.Ret));

                MethodDefinition updateSgMd = RequireMethod(sysGuiderType, "UpdateSysGuiderData", 0);
                ExpandShortBranches(updateSgMd.Body);
                ILProcessor uil = updateSgMd.Body.GetILProcessor();
                Instruction lastIns = updateSgMd.Body.Instructions[updateSgMd.Body.Instructions.Count - 1];
                if (lastIns.OpCode != OpCodes.Ret)
                {
                    throw new InvalidOperationException("Expected trailing ret in SysGuiderMgr::UpdateSysGuiderData");
                }
                Instruction setFalse = uil.Create(OpCodes.Ldc_I4_0);
                Instruction storeNewGuider = uil.Create(OpCodes.Stsfld, newGuiderFd);
                Instruction finalRet = uil.Create(OpCodes.Ret);
                lastIns.OpCode = setFalse.OpCode;
                lastIns.Operand = setFalse.Operand;
                uil.InsertAfter(lastIns, storeNewGuider);
                uil.InsertAfter(storeNewGuider, finalRet);
            }
            SetReturnConstInt(RequireMethod(sysGuiderType, "get_IsGuideDisabled", 0), 1);
            SetReturnConstInt(RequireMethod(sysGuiderType, "get_IsBlocking", 0), 0);
            SetReturnVoid(RequireMethod(sysGuiderType, "ShowBlocker", 0));
            SetReturnConstInt(RequireMethod(sysGuiderType, "IsSysGuiderFinish", 1), 1);
            SetReturnConstInt(RequireMethod(sysGuiderType, "GetBattleGuideDateByIndex", 1), 1);
            SetReturnConstInt(RequireMethod(sysGuiderType, "GetSysguiderDataByIndex", 1), 1);
            SetReturnVoid(RequireMethod(sysGuiderType, "SetBattleGuideDataByIndex", 2));
            SetReturnVoid(RequireMethod(sysGuiderType, "SetSysguiderDataByIndex", 2));
            SetReturnVoid(RequireMethod(sysGuiderType, "SendBattleGuiderStep", 0));
            SetReturnVoid(RequireMethod(sysGuiderType, "RecordGuiderStep", 3));
            SetReturnVoid(RequireMethod(sysGuiderType, "Entry", 1));
            SetReturnVoid(RequireMethod(sysGuiderType, "NewSysGuiderHandle", 1));
            SetReturnVoid(RequireMethod(sysGuiderType, "BeginSysGuider", 2));
            SetReturnConstInt(RequireMethod(sysGuiderType, "PVPNewGuider", 0), 0);
            SetReturnConstInt(RequireMethod(sysGuiderType, "PVPMobaGuider", 0), 0);
            SetReturnVoid(RequireMethod(sysGuiderType, "OnPVPGuideDialogClosed", 0));
            SetReturnVoid(RequireMethod(RequireType(mod, "SysGuiderMgr/GuiderUILoad"), "Load", 2));

            // XiaoShiMeiPromptTaskManager::Update runs even when IsGuideDisabled == true -> seal Update & callbacks directly
            SetReturnVoid(RequireMethod(RequireType(mod, "XiaoShiMeiPromptTaskManager"), "Update", 1));
            TypeDefinition xsmTaskCtrlType = RequireType(mod, "XiaoShiMeiPromptTaskCtrl");
            SetReturnVoid(RequireMethod(xsmTaskCtrlType, "Update", 0));
            SetReturnVoid(RequireMethod(xsmTaskCtrlType, "TaskNodeStartCallback", 1));
            SetReturnVoid(RequireMethod(xsmTaskCtrlType, "PlaySound", 2));
            SetReturnVoid(RequireMethod(RequireType(mod, "XiaoShiMeiDialogGuide"), "PlayVoice", 0));

            // BagPStoneCtrl::StartPStoneSchemeGuide coroutine weak-guide finger seal
            TypeDefinition bagStoneType = RequireType(mod, "BagPStoneCtrl");
            int disabledStoneGuideCoroutines = 0;
            foreach (TypeDefinition nt in bagStoneType.NestedTypes)
            {
                if (nt.Name.StartsWith("<StartPStoneSchemeGuide>"))
                {
                    SetReturnConstInt(RequireMethod(nt, "MoveNext", 0), 0);
                    disabledStoneGuideCoroutines++;
                }
            }
            if (disabledStoneGuideCoroutines < 1)
            {
                throw new InvalidOperationException("Expected <StartPStoneSchemeGuide> coroutine nested type not found in BagPStoneCtrl");
            }

            // BattleChatSwitcher::Awake frame-0 "SysBattleChatGuide" popup strip (preserves OpenInputUI -> "BattleChat"!)
            MethodDefinition chatAwakeMd = RequireMethod(RequireType(mod, "BattleChatSwitcher"), "Awake", 0);
            ExpandShortBranches(chatAwakeMd.Body);
            {
                var cIns = chatAwakeMd.Body.Instructions;
                bool strippedChatGuide = false;
                for (int i = 1; i + 7 < cIns.Count; i++)
                {
                    if (cIns[i].OpCode == OpCodes.Ldstr && (cIns[i].Operand as string) == "SysBattleChatGuide")
                    {
                        MethodReference enCall = cIns[i + 4].Operand as MethodReference;
                        FieldReference flagFd = cIns[i + 7].Operand as FieldReference;
                        if (enCall == null || enCall.Name != "EnableInterface" || flagFd == null || flagFd.Name != "guideUIPopup")
                        {
                            throw new InvalidOperationException("Unexpected IL pattern around SysBattleChatGuide in BattleChatSwitcher::Awake");
                        }
                        AssertNoExternalBranchTargetsRange(chatAwakeMd, i - 1, i + 7);
                        for (int k = i - 1; k <= i + 7; k++)
                        {
                            cIns[k].OpCode = OpCodes.Nop;
                            cIns[k].Operand = null;
                        }
                        strippedChatGuide = true;
                        break;
                    }
                }
                if (!strippedChatGuide)
                {
                    throw new InvalidOperationException("Expected SysBattleChatGuide block not found in BattleChatSwitcher::Awake");
                }
            }

            // Global UIManager::EnableInterface firewall for all 39 novice guide panels (MessageBox / ResultFrame / BattleChat / ChatPanel untouched!)
            PrependBoolInterceptVoid(
                RequireMethod(RequireType(mod, "MAMI.UIManager"), "EnableInterface", 4),
                ImportHook(mod, hooksType, "ShouldBlockNoviceGuideInterface", 1),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            Console.WriteLine("[WemobaPatcher] Applied BattleTower AI safeguard & full-chain novice guide / crystal-attack / equip-hand elimination (duanyu16/17/20/21 + BattleGuideMgr + MaskPanelCtrl + SysGuiderMgr + XiaoShiMei + UIManager firewall).");
        }
```

---

## 四、隔离原型编译与 5 道 CIL 静态门禁实测结果

在 `/tmp/gemini_remove_guides` 中基于最新工作区只读副本完成全流程构建与静态校验，实测输出如下：

1. **Stage 1 — `WemobaPatcher.exe` 编译（`mcs -warnaserror`）**：`0 errors, 0 warnings`。
2. **Stage 2 — `WemobaPatcher.exe --prepare`**：成功生成 `Assembly-CSharp-public.dll`。
3. **Stage 3 — `WemobaLanRuntime.dll` 编译（`mcs -nostdlib -sdk:2 -target:library -optimize+ -warnaserror`）**：`0 errors, 0 warnings`（产物 `137 KB`）。
4. **Stage 4 — `WemobaPatcher.exe --apply`**：
   ```text
   [WemobaPatcher] Applied BattleTower AI safeguard & full-chain novice guide / crystal-attack / equip-hand elimination (duanyu16/17/20/21 + BattleGuideMgr + MaskPanelCtrl + SysGuiderMgr + XiaoShiMei + UIManager firewall).
   [WemobaPatcher] Successfully wrote patched v55-merged Assembly-CSharp.dll -> /tmp/gemini_remove_guides/build_out/out/Assembly-CSharp.dll
   ```
5. **Gate 1a — `--verify-notserialized`**：
   ```text
   [WemobaPatcher] Verified IsNotSerialized safety on all 747 promoted non-SerializeField instance fields (and preserved [SerializeField] fields).
   ```
6. **Gate 1b — `monodis --assemblyref`（Unity `2.0.5.0` 纯净度检查）**：
   - `WemobaLanRuntime.dll` 仅引用 `mscorlib 2.0.5.0`、`System 2.0.5.0`、`UnityEngine 0.0.0.0`、`Assembly-CSharp 0.0.0.0`、`Assembly-CSharp-firstpass 0.0.0.0`；`0` 条 `Version=4.x`、`0` 条 `System.Core`。
   - 修补后 `Assembly-CSharp.dll`：`0` 条 `Version=4.x`。
7. **Gate 1c — `monodis --methodspec`（跨模块泛型 `MethodSpec` 零容忍检查）**：
   - `WemobaLanRuntime.dll`：`0` 条 `MethodSpec`。
   - `Assembly-CSharp.dll`：`0` 条指向 `WemobaLan` 的跨模块 `MethodSpec`。
8. **Gate 2 & 3 — 全量 `monodis` 反汇编与字节码后验断言**：
   - `WemobaLanRuntime.dll` 反汇编 `32,085` 行：`stderr = 0 bytes`、`0 BROKEN`、`0 OnGUI`。
   - 修补后 `Assembly-CSharp.dll` 反汇编 `1,769,867` 行：`stderr = 0 bytes`、`0 BROKEN`。
   - 修补后关键方法 CIL 后验断言全通过：
     ```text
     POST-PATCH Moba.MobaMiniMap::HitActorDamage (215 ins):
       duanyu16=False duanyu17=False duanyu20=False duanyu21=False _AddSignalPoint=True
     POST-PATCH BattleGuideMgr::PreChangeScene (1 ins): IL_0000: ret
     POST-PATCH BattleGuideMgr::PlayGuideById (1 ins):  IL_0000: ret
     POST-PATCH ListenPVPOperationEx::CheckBuyItem (2 ins): IL_0000: ldc.i4 0; IL_0005: ret
     POST-PATCH SysGuiderMgr::get_IsGuideDisabled (2 ins):  IL_0000: ldc.i4 1; IL_0005: ret
     POST-PATCH SysGuiderMgr::IsSysGuiderFinish (2 ins):    IL_0000: ldc.i4 1; IL_0005: ret
     POST-PATCH XiaoShiMeiPromptTaskManager::Update (1 ins): IL_0000: ret
     POST-PATCH MAMI.UIManager::EnableInterface (25 ins):
       IL_0000: ldarg.1
       IL_0001: call System.Boolean WemobaLan.LanHooks::ShouldBlockNoviceGuideInterface(System.String)
       IL_0006: brfalse IL_000c
       IL_000b: ret
     PRESERVED MobaMiniMap: duanyu18(allyTowerDead)=True duanyu19(enemyTowerDead)=True duanyu15(dragon)=True
     ```
9. **临时目录清理与只读边界核验**：`/tmp/gemini_remove_guides` 已通过 `rm -rf` 彻底删除并校验不存在；工作区内所有 `.cs` / `.ts` / `build.sh` / `.apk` 均未发生任何写入。
