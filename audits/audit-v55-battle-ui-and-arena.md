# `v55-merged` 局内右侧技能攻击键右移 + 水晶结算防闪退 + 竞技场皮肤只读核验报告

> 核验基准：`game-adventure-v55-merged-a16.apk` -> `assets/bin/Data/Managed/Assembly-CSharp.dll`（只读对照 `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs`、`LanHooks.cs`、`WemobaLanSession.cs`）。

---

## 一、局内右侧技能键与攻击键右移（100% 保持 21:9 全面屏）

### 1. `WidescreenSafe55` 精确 IL 与调用点
| 方法 | `v55-merged` 精确逻辑 | 全程序集唯一调用点 |
| :--- | :--- | :--- |
| `GetSafeInsetRatio()` | `Screen.width / (float)Screen.height > 1.85f ? 0.04f : 0f` | 内部被下述 4 个方法调用 |
| `GetSafeLeftViewport(Camera)` | `(!cam \|\| !cam.orthographic) ? 0f : GetSafeInsetRatio()` (`IL_0000..0022`) | `NGUITools::GetSides` `IL_000d`（左边界 `mSides[0]`） |
| `GetSafeRightViewport(Camera)` | `(!cam \|\| !cam.orthographic) ? 1f : 1f - GetSafeInsetRatio()` (`IL_0000..0028`) | `NGUITools::GetSides` `IL_005a`（右边界 `mSides[2]`；注：`mSides[1/3]` 的 X 恒为 `0.5f`，右移右边界**不会**偏移 NGUI3 `UIRect` 居中控件） |
| `AdjustPixelRect(Rect)` | `inset = r.width * ratio; r.xMin += inset; r.xMax -= inset;` (`IL_0000..003c`) | `UIAnchor::Update` `IL_02ec`（`container == null && uiCamera != null` 分支） |
| `GetSafeScreenWidth()` | `Mathf.RoundToInt(Screen.width * (1f - 2f * ratio))` (`IL_0000..002e`) | `UIAnchor::Update` `IL_013b`（`container` 为无裁剪 `UIPanel` 分支：`mRect.xMin = -w * halfScale; mRect.xMax = -mRect.xMin;`） |

### 2. 局内右下角 HUD 停靠机制核验（无写死全局 `localPosition` 绕过锚点）
- **快捷商店 (`QuickShopCtrl::UIModeChanged`, `IL_0037..010a`)**：通过 `shopEntry.GetComponent<UIWidget>()` 设置 NGUI3 `UIRect` 右锚点（五指山 `left/right=(1f,-90/-10)`，灯笼 `(1f,-171/-91)`）并 `ResetAnchors()`，走 `NGUITools.GetSides -> GetSafeRightViewport`。
- **技能键 + 召唤师技能 (`Moba.SkillListCtrl` + `PlaySkill`)**：`SkillListCtrl` 使用 `UIWidget` 右锚点（`skillListAnchor`、`downSlotCtrl`、`rightSlotCtrl`，`SetDenglongLayout` / `SetWuzhishanLayout` 中 `downSlotCtrl` 设 `left/right=(1f,-521/-421)` 或 `(1f,-449/-349)` 后 `ResetAnchors()`），各 `PlaySkill` 挂在槽位子节点下走局部相对坐标。
- **普攻键 + 选敌锁定键 (`UpDownLock`)**：使用 `UIAnchor anchorSkillRight` 与 `UIAnchor anchorSkillBottom`（在 `SwitchCastStyle` 中 `enabled = true`），`SetAttackPostion` 仅写槽位内相对偏移 `(0,0)` 或 `(-15,12)`。
- **生命周期**：`Moba.BattleUitls.CurrentBattle` 在 `BattleDriver::OnInit`（`IL_003e`）赋值，早于局内 UI 创建及 `UIAnchor::Start()`，退出战斗时在 `BattleDriver::OnDeInit` / `TerminateBattle` 置 `null`，时序完全闭合。

### 3. 结论与 `UIAnchor::Update` 两个必做边界兜底
- **结论**：在 `BattleUitls.CurrentBattle != null` 时仅将右边缘内缩从 `0.04f` 降至 `0.004f`（左边缘保持 `0.04f`、大厅/首页 `CurrentBattle == null` 100% 不变），可使局内右下角**普攻键 + 技能键 + 召唤师技能 + 快捷商店**整体精准右移 `(0.04 - 0.004) * W`（`3200×1440` 下 **`+115.2px`**，`2400×1080` 下 **`+86.4px`**），**100% 不破坏 21:9 全面屏**，且**摇杆与技能释放触控零偏移**：
  - 点击命中：`FingerGestureBaseUI::IsHovered` 走 `UICamera.Raycast` 命中按钮自身随动的 `Collider`，1:1 对齐。
  - 轮盘施法：`AidSkillRecocgnize::Start`（`IL_0086..019f`）原生带 `Screen.width - 1` 屏幕右边界防出界钳制，`CalcJoystickTouch` 实时按 `aidLightRing` 世界转屏幕坐标算拖拽向量，零偏移。
  - 左摇杆（`EasyJoystick`）与点选施法（`SkillRecognize`）不受影响。
- **两个必须注意的 `UIAnchor::Update` 注入细节**（对 `LanHooks.AdjustBattlePixelRect` 的修正建议）：
  1. **防止 `UIAnchor` 居中控件右偏 `+57.6px`**：`UIAnchor::Update` 在 `IL_02fc..0319` 用 `(mRect.xMin + mRect.xMax) * 0.5f` 计算水平中心；若 `AdjustBattlePixelRect` 无条件改 `xMax = 0.996W`（而 `xMin = 0.04W`），所有 `side == Top/Center/Bottom` 的无容器 `UIAnchor` 都会右偏 `+0.018W`。应将 `UIAnchor` 传入辅助方法：**仅当 `anchor.side` 为 `TopRight(4)`、`Right(5)` 或 `BottomRight(6)` 时**才把 `mRect.xMax` 外扩至 `0.996W`。
  2. **兼容 `container == 根无裁剪 UIPanel` 的 `UIAnchor`**：若 `anchorSkillRight` 绑了根 `UIPanel`（`clipping == 0`），`UIAnchor::Update` 走 `IL_013b`（`GetSafeScreenWidth()`）而非 `IL_02ec`（`AdjustPixelRect`）。在 `IL_018d` 同样对 `side in {TopRight, Right, BottomRight}` 覆盖 `mRect.xMax = Screen.width * (0.5f - 0.004f) * 2f * halfScale`（即 `(0.5f - 0.004f) * Screen.width * pixelSizeAdjustment`），即可 100% 覆盖两种 Prefab 配置。

```csharp
public static Rect AdjustBattleAnchorRect(UIAnchor anchor, Rect mRect, float fullWidth, bool isCenteredLocalRect)
{
    if (anchor == null || Moba.BattleUitls.CurrentBattle == null || WidescreenSafe55.GetSafeInsetRatio() <= 0f)
        return mRect;
    if (anchor.side == UIAnchor.Side.Right || anchor.side == UIAnchor.Side.TopRight || anchor.side == UIAnchor.Side.BottomRight)
    {
        if (isCenteredLocalRect)
            mRect.xMax = fullWidth * (0.5f - 0.004f); // container == unclipped UIPanel 分支 (fullWidth = Screen.width * pixelSizeAdjustment)
        else
            mRect.xMax = fullWidth * (1f - 0.004f);   // container == null pixelRect 分支 (fullWidth = origPixelRect.width)
    }
    return mRect;
}
```

---

## 二、水晶爆炸后点击结算防闪退核查

### 1. 离线单机与联机 5V5 结算至返回大厅完整调用链
1. **`BattlePvcMobaResultEvaluator::OnBaseDestroyed` (`IL_0000..0088`)**：置 `ResultType = 1/2`、`BattleWinType = 3`。联机 5V5 与离线人机/单机排位均为 `MobaGameType.gameType == 0`（离线自定义房 `Default == true` 初始也为 `0`），执行 `PlayBattleEndMovie()` -> `OnBattleFinished()`（`CalcKDA` + `SetMVP` + `SetPVCBattleStatistic` 写入 `battleInfo`；仅 `Default == true` 会在 `IL_005c` 把 `gameType` 改为 `2`）-> `m_bBattleEnd = true`。
2. **`PVCMobaBattle::OnFixedUpdate` -> `PvcMobaPhase_Complete::OnEnter` (`IL_0000..007e`)**：记 `m_StartTime = Time.fixedTime`、`showEfxTime = 6f`，调 `battle.OnCleanBattleUI(true)`；联机 `LanHooks.OnBattleComplete` 发 `END_MATCH_REQ` + `LEAVE_ROOM_REQ` 并置 `MatchEndReported = true, IsOnlineRoom = false`。
3. **6 秒本地推进与首次 `CleanBattle` (`PvcMobaPhase_Complete::OnFrame`, `IL_0019..016e`)**：
   - 联机由 `WemobaLanLockstepDriver::StepLockstepFrames` 在 `MatchEndReported == true` 下每 `0.066s` 本地推进空帧。
   - 满 6 秒调 `PvcMobaPhase_Complete::CleanBattle()`（把红蓝英雄列表拷入 `PVCMobaBattle.BlueTeamHeros/RedTeamHeros` 并调 `DoWillFinishBattle()` 置 `m_bWillEndBattle = true`），再弹出 `BattleResultEfxWin/Lose`。
   - 该帧末尾 `CheckAndFinishBattleIfNeeded()` / `LocalBattleDriver::UpdateLogic` 调 `TransAction::CleanBattle()` -> `BattleDriver::TerminateBattle(isClean: false, true, true)`：执行 `PVCMobaBattle::OnDeInit()` -> `Battle::OnDeInit()`（`mBlueTeam/mRedTeam/mPlayerManager` 置 `null`），**但因 `isClean == false` 保留 `BattleUitls.CurrentBattle` 与 `BattleDriver.Instance` 非空**（供 `ShowBattleResultFrame` 与 `UpdateLocalBattleCommonData` 读取）。
4. **点击横幅 -> `ResultFrameCtrl` -> 点击「继续」(`ClickContinue`) -> `CleanupBattleScene`**：
   - `BattleResultEfx::OnBGClick/Update` -> `ShowBattleResultFrame()` -> 打开 `"ResultFrame"` -> `ResultFrameCtrl::OnShow` -> `ResultData::RefreshResult`（内部调 `GodxRankedLocal::Finish(won)`）。
   - `ResultFrameCtrl::ClickContinue`：`gameType == 0` 打开 `"Loading"` 并置 `m_bReadyExit = true`，91 帧后 `ResultFrameCtrl::Update` 调 `TransAction::ChangeScene(Menu, "mainmenu", ...)`（`gameType == 2` 立即调 `ChangeScene`）。
   - `ChangeScene` -> `CleanupBattleScene(true)` -> `TerminateBattle(isClean: true, true, true)`（幂等空跑 `Battle::OnDeInit` 后将 `CurrentBattle` / `BattleDriver.instance` 置 `null`）-> `UnregisterBattleStarter()` -> `Destroy(PvpBattleTest)` -> `PvpBattleTest::OnDestroy()` -> `WemobaLanLockstepDriver::OnDeInit()` -> `ResetOnlineState("OFFLINE (READY)")`。

### 2. 核查出的 4 个风险点与最小修复代码
`WemobaLanLockstepDriver` 的 66ms 推进与 `TerminateBattle -> OnDeInit` 释放顺序本身无 `Battle` 二次释放崩溃，但存在以下 **4 个真实缺陷/竞态**：

1. **`GodxRankedLocal` 串染联机 5V5 + `GodxLeaderboards::RecordPvp` 空指针**：
   - `TerminateBattle(false)` 已置 `mBlueTeam = null`，随后 `ResultData::RefreshResult -> GodxRankedLocal::Finish -> GodxLeaderboards::RecordPvp`（`IL_003c`）读 `CurrentBattle.BlueTeam.Members` 必抛 NRE；且若玩家此前点开过单机排位（`GodxRankedLocal.ranked == true`）再进联机，`HandleMatchInit` 未清 `GodxRankedLocal.Clear()`，联机结算会误改单机排位分并在返回大厅时被 `GodxRankedLocal::Destination` 劫持跳往单机排位页 `(UIEntryFun)82`。
   - **修复**：在创建/加入联机房与 `WemobaLanSession.HandleMatchInit` 开头调 `GodxRankedLocal.Clear();`。
2. **`BattleResultEfx::OnBGClick` 未设 `m_bResultFrameShow = true` 导致双击/6s 定时器重入 `ResultData::SetTeamMemberResult`**：
   - `OnBGClick`（`IL_0000..0006`）既未判也未置 `m_bResultFrameShow = true`，而 `ResultData::SetTeamMemberResult` 未清空 `RedTeamStatisticSortedList` / `BlueTeamStatisticSortedList` / `teamLineIndices`，同帧或连点重入会导致队伍统计列表翻倍（10 人）；`ResultFrameCtrl::ClickContinue`（`gameType == 0`）也未判 `if (m_bReadyExit) return;`。
   - **修复**：
     ```csharp
     // 注入 BattleResultEfx::ShowBattleResultFrame 头部（返回 true 则拦截 return）：
     public static bool GuardShowBattleResultFrame(BattleResultEfx efx)
     {
         if (efx == null) return false;
         if (efx.m_bResultFrameShow) return true;
         efx.m_bResultFrameShow = true;
         if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.ResultData != null)
         {
             ResultData rd = CoreEntry.uiMgr.DataRoot.ResultData;
             if (rd.RedTeamStatisticSortedList != null) rd.RedTeamStatisticSortedList.Clear();
             if (rd.BlueTeamStatisticSortedList != null) rd.BlueTeamStatisticSortedList.Clear();
             if (rd.teamLineIndices != null) rd.teamLineIndices.Clear();
         }
         return false;
     }

     // 注入 ResultFrameCtrl::ClickContinue 头部（返回 true 则拦截 return）：
     public static bool GuardResultClickContinue(ResultFrameCtrl ctrl)
     {
         return ctrl != null && ctrl.m_bReadyExit;
     }
     ```
3. **结算界面停留期间在途 TCP `ROOM_STATE` / `MATCH_INIT` 包复活 `IsOnlineRoom = true`**：
   - `PvpBattleTest` 在结算页仍每帧调 `PollNetwork()`；若 `ReportEndMatch` 后收到在途 `ROOM_STATE`（`WemobaLanSession.cs:560`），会把 `IsOnlineRoom` 重新置回 `true`。
   - **修复**：在 `WemobaLanSession.DispatchPacket` 的 `ROOM_STATE`、`MATCH_INIT`、`BATTLE_START`、`MATCH_ENDED` 分支顶部加 `if (MatchEndReported) break;`。
4. **水晶爆炸前中途退出战斗时 `WemobaLanLockstepDriver::OnDeInit()` 漏清 `IsOnlineGame`**：
   - 当前 `OnDeInit()` 仅当 `MatchEndReported || (IsOnlineGame && !Socket.IsConnected)` 才调 `ResetOnlineState`；若连接正常时中途退局，`IsOnlineGame` 残留为 `true`。
   - **修复**：
     ```csharp
     public override void OnDeInit()
     {
         base.OnDeInit();
         _syncCmd.CleanSync();
         if (WemobaLanSession.IsOnlineGame || WemobaLanSession.MatchEndReported)
         {
             if (WemobaLanSession.IsOnlineRoom && WemobaLanSession.Socket.IsConnected && !WemobaLanSession.MatchEndReported)
                 WemobaLanSession.RequestLeaveRoom();
             WemobaLanSession.ResetOnlineState("OFFLINE (READY)");
         }
     }
     ```

---

## 三、`v55-merged` `LocalArena18`（及实际生效的 `GodxModesLocal`）皮肤逻辑核验

### 1. `LocalArena18` 内部方法核验
- `LocalArena18::Lineup(int[] ids, ulong owner, bool usePlayerSkins)`（`IL_0036..004c`）：由 `LocalArena18::Challenge` 调用（我方 `stTeamA` 传 `usePlayerSkins = true` 调 `HeroSkinMgr.GetUseSkinId(ids[i])`；敌方 `stTeamB` 传 `false` 留 `SkinList[i] = 0`）。
- **重大发现**：全程序集调用图核验确认，在 `v55-merged` 中 **`LocalArena18::Open / Challenge / Lineup / Supply` 无任何外部调用者（处于未挂载状态）**！只改 `LocalArena18::Lineup` 在 `v55-merged` 中**不会生效**。

### 2. `v55-merged` 离线角斗场真实生效链路与两处皮肤拦截点
1. **实际阵容生成点 — `GodxModesLocal::EnterArena(ulong)` -> `GodxModesLocal::ArenaTeam(List<int> ids, ulong owner)`**：
   - `OffLineArenaPlayerItemCtrl::OnChallengeButtonClick` -> `NetSyncMessage::AsyncArenaEnterRequest` -> `GodxModesLocal::EnterArena` 分别构造我方 `stTeamA`（`owner == RoleInfoCache.playerID`）和防守人机 `stTeamB`（`owner = 880000..880004`）。
   - `GodxModesLocal::ArenaTeam`（`IL_0048..0066`）已先将 `ids[i]` 压栈：当 `owner == RoleInfoCache.playerID` 时调 `HeroSkinMgr.GetUseSkinId(ids[i])` 存 `SkinList[i]`；**否则执行 `IL_0064: pop; IL_0065: ldc.i4.0` 硬编码人机皮肤为 `0`**。
2. **实际战场模型消费点 — `ArenaBattleCreator::BeginCreateBattle` -> `GodxModesLocal::ArenaHeroData(HeroDataCS req)`（致命丢弃点）**：
   - `BeginCreateBattle` 把 `stTeamA/stTeamB` 的 `SkinList[i]` 赋给 `req.dwUsingSkin` 后调 `GodxModesLocal::ArenaHeroData(req)`，再传给 `GameContext::InitLocalTeam`（仅读 `MBHeroData.heroID` 与 `heroSeverData.dwUsingSkin` 填入 `BattleHeroCreationParams.skinId`，最终由 `GodxModesLocal::CreateArenaTeam` `IL_03d8` `BattleTeam.CreateHero(..., skinId)` 实例化皮肤）。
   - **缺陷**：`GodxModesLocal::ArenaHeroData(req)`（`IL_0000..0016`）只读 `req.wID` 去 `HeroCache.GetHeroDataByID(req.wID, true)` 取玩家自己的缓存单例，**完全丢弃了 `req.dwUsingSkin`**！

### 3. 精确修复方案（双点闭环，兼顾 `LocalArena18`）
1. **`GodxModesLocal::ArenaTeam` `IL_0064..0065`**：将 `pop; ldc.i4.0` 替换为 `call Int32 WemobaLan.LanHooks::PickArenaBotSkin(Int32)`（消费栈顶现成的 `ids[i]`，我方仍走 `HeroSkinMgr.GetUseSkinId`）。（可同步把 `LocalArena18::Lineup` 接到 `LanHooks.ResolveArenaLineupSkin` 保持兼容）。
2. **`GodxModesLocal::ArenaHeroData(HeroDataCS req)`**（必改）：不再丢弃 `req.dwUsingSkin`，改为用 `req.wID` + `req.dwUsingSkin` 构造独立 `MBHeroData`（不污染 `HeroCache` 玩家缓存）：
   ```csharp
   public static MBHeroData BuildArenaHeroData(HeroDataCS req)
   {
       if (req == null) return null;
       HeroDataCS copy = new HeroDataCS();
       copy.wID = req.wID;
       copy.dwUsingSkin = req.dwUsingSkin;
       copy.stAttrData.wLevel = 1;
       HeroDescCompress cfg = HeroCache.GetHeroConfigByID((int)req.wID);
       if (cfg != null) copy.stAttrData.bStar = cfg.bDefaultStar;
       return MBHeroData.CreateHeroDataBySeverData(copy);
   }
   ```
