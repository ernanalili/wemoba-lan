# 纯净 V54 客户端补丁核心只读审计报告（audit-core-v54）

- **审计对象**：`wemoba-lan/client-patch/`（只读审计，未修改任何源码、脚本或 APK）
- **基准底包**：`game-adventure-v54-android15.apk`
  - `assets/bin/Data/Managed/Assembly-CSharp.dll`：`61,850,624` bytes
  - `assets/bin/Data/mainData`：`7,458,780` bytes
- **结论概览**：**0 个 P0**，**1 个 P1**，**4 个 P2**。核心联机架构、单次分配收包、三档追帧、`mainData` 精确偏移、零 V55 残留及零自绘大厅覆盖层均核验通过。

## 发现汇总（按严重级）

| 级别 | 编号 | 位置 | 问题概要 |
| --- | --- | --- | --- |
| **P1** | F-01 | `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:54-62` | `OnDeInit()` 仅在 `MatchEndReported == true` 时重置联机状态；中途异常退出战场可能残留脏状态 |
| **P2** | F-02 | `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:183-189` | 红方 180° 相机仅依赖 `BattleCamera.Instance.Reset()` 且 `catch { }` 静默吞异常，未显式调用/校验 `SetCameraRootLocalRotation` |
| **P2** | F-03 | `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:680`、`WemobaLanSocket.cs:257-261` | 错误脱敏仅替换默认域名与旧 IP，未同时剥离动态切换的 `ServerHost` 及非空 `CreateRoomSecret` |
| **P2** | F-04 | `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:370` | 追帧 `backlog` 使用 `(int)HighestReceivedFrame - (int)_currFrame`，建议改用 `long` 避免理论符号溢出 |
| **P2** | F-05 | `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:150,186` | `CreateRoomSecret` 以明文存于 `PlayerPrefs("wemoba_lan_create_secret")`（属 Unity 4 免输口令便利折中，仅记录备查） |

## 分维度核验详情

### 1. 纯净 V54 兼容性与 V55 残留扫描（通过）
- 全目录正则扫描 `GodxBotRoster|GodxRankedLocal|GodxLocalSkin|GodxLocalProfile|WidescreenSafe55`：**0 处代码引用**（仅 2 处注释：`WemobaLanSession.cs:50`、`WemobaPatcher.cs:802`）。
- 使用 `/opt/homebrew/bin/monodis --typedef` 与字节级符号核验纯净 V54 `Assembly-CSharp.dll`：
  - 确认存在：`HeroSkinItem`、`BattleCamera`、`Moba.ArenaBattleCreator`、`ObBattleEnter`、`ArenaBattleEnter`、`GuideBattleEnter`、`LocalBattleTest`、`ReplayBattleEnter`，以及符号 `SetCameraRootLocalRotation`、`UseSkin`、`battleTeamType`、`ChangePVCBloodDisp`。
  - 确认不存在：`GodxBotRoster`、`GodxRankedLocal`、`GodxLocalSkin`、`GodxLocalProfile`、`WidescreenSafe55`。
- `WemobaPatcher.cs` 中 `PromoteVisibility` 仅包含纯净 V54 类型，支持 `--verify-notserialized` 校验非 `[SerializeField]` 提升字段，并拒绝 `.NET 4.x` `AssemblyReference`。

### 2. 红方 180° 官方相机、HUD 与 `battleTeamType`（通过 / 含 F-02 P2）
- `WemobaPatcher.cs` `ApplyRedTeamBattleTeamTypeFix` 已修补全部 6 个入口（`Moba.ArenaBattleCreator::BeginCreateBattle`、`ArenaBattleEnter::OnBattlePreCreated`、`LocalBattleTest::OnBattlePreCreated`、`GuideBattleEnter::OnBattlePreCreated`、`ObBattleEnter::OnBattlePreCreated`、`ReplayBattleEnter::OnBattlePreCreated`），调用 `LanHooks::ResolveLocalBattleTeamType`（`MyTeam == 1` 返回蓝方 `1`，否则红方 `0`）。
- `WemobaLanLockstepDriver.Start()`（`149-189`）正确同步 `SetControlPlayerId`、`SetControlTeamType`、`CoreEntry.gameContext.battleTeamType`、`OwnerPlayerObjID`，广播 `PlayerPostInit`，通过 `ChangePVCBloodDisp(ally == myControlledActor)` 刷新友军血条颜色，并调用 `BattleCamera.Instance.Reset()`。
- **F-02（P2）**：未在补丁代码中显式调用 `BattleCamera::SetCameraRootLocalRotation`，且 `BattleCamera.Instance.Reset()` 外层为 `catch { }`。
  - **最小修复**：
```csharp
if (BattleCamera.Instance != null)
{
    try
    {
        BattleCamera.Instance.Reset();
    }
    catch (Exception ex)
    {
        Debug.LogWarning("[WemobaLan] BattleCamera.Reset failed: " + ex);
    }
}
```

### 3. 3D 选人界面皮肤「使用」按钮（通过）
- `WemobaPatcher.cs` 已 hook `HeroSkinItem::UseSkin(1)` → `LanHooks::OnHeroSkinItemUse(1)` → `WemobaLanNativeRoomUI.HandleHeroSkinItemUse(item)`。
- 执行顺序正确：`HeroSkinMgr.UseHeroSkin` → 更新 `hd.heroSeverData.dwUsingSkin` → 同步离线 PVE `stTeamA.astPlayerList[0].SkinList[0]` → 更新 3D 模型 `item.heroModel.SetHeroModel/heroSkin` → 遍历 `HeroSkinMgr.skinItemList` 调 `SetUseInCombat(item.skinId)`（切为「使用中」）→ 若在联机房间则调 `RequestSelectHero` 同步房间快照，否则保存 `PlayerPrefs`。

### 4. 水晶爆炸后本地空帧推进与状态重置（含 F-01 P1）
- `WemobaLanLockstepDriver.cs`：`OnInit`（`45-53`）重置 `_postMatchLocalTickInit = false; _lastPostMatchLocalTickTime = 0f;`；`StepLockstepFrames`（`320-366`）在 `MatchEndReported == true` 时先排空残余服务器帧，再检查 `m_bWillEndBattle || m_bBattleIsFinished`，以 `0.066f` 间隔（每 tick 最多 2 帧、漂移 `> 0.264f` 钳制）本地推进 `localFb.FrameNo = (uint)(_currFrame + 1L)`，保证帧号严格单调递增。
- **F-01（P1）**：`WemobaLanLockstepDriver.cs:54-62`
```csharp
public override void OnDeInit()
{
    base.OnDeInit();
    _syncCmd.CleanSync();
    if (WemobaLanSession.MatchEndReported)
    {
        WemobaLanSession.ResetOnlineState("OFFLINE (READY)");
    }
}
```
  - **根因**：仅当 `MatchEndReported == true` 才清理联机状态；若玩家在对局中经非结算路径强退、返回大厅或切入下一局，`IsOnlineGame`、`RoomCode`、`_frameBuffer` 与 `_actorIdToSlot` 可能残留，导致 `PollNetwork()` 继续触发自动重连或污染下一局状态。
  - **最小修复**（保留赛中重连语义时仅在已脱离联机战斗场景且未处于重连中时清理，或由退出入口显式重置）：
```csharp
public override void OnDeInit()
{
    base.OnDeInit();
    _syncCmd.CleanSync();
    if (WemobaLanSession.MatchEndReported || (WemobaLanSession.IsOnlineGame && !WemobaLanSession.Socket.IsConnected))
    {
        WemobaLanSession.ResetOnlineState("OFFLINE (READY)");
    }
}
```
  （若确定不会在对局中触发 `OnDeInit()` 后再重连，也可直接无条件调用 `ResetOnlineState`。）

### 5. 性能优化核验（通过 / 含 F-04 P2）
- **`WemobaLanSocket.cs` `ReceiveLoop`（`393-460`）**：单次分配直读（复用 `headerBuf[4]`、`msgTypeBuf[1]`，按 `payloadLen` 直接 `new byte[payloadLen]`，空包复用 `EmptyPayload`）；严格校验 `bodyLen < 1 || bodyLen > LanProtocol.MAX_PACKET_LENGTH`；`ReadExact` 完整处理半包与 `n <= 0` 断连；`MAX_INBOX_PACKETS = 4096` 溢出时仅在 `_pausedInBackground` 且为 `FRAME_BROADCAST` 时丢帧，否则走 `OnSocketFault`。无截断/越界/半包风险。
- **`WemobaLanLockstepDriver.cs` 三档追帧（`370-376`）**：`backlog >= 10 ? 8 : (backlog >= 3 ? 2 : 1)`。
  - **F-04（P2）**：建议改为 `long backlog = (long)WemobaLanSession.HighestReceivedFrame - _currFrame;`。
- **`patch_maindata.py` 与纯净 V54 `mainData` 偏移核验（100% 匹配）**：
  - 文件大小：`7,458,780` bytes（一致）
  - `609728` (`m_CurrentQuality`)：`i32 = 0` (`00000000`) → `1`
  - `609792` (`Fastest.vSyncCount`)：`i32 = 0` (`00000000`) → `0`
  - `609832` (`shadowResolution`)：`i32 = 0` (`00000000`) → `2`
  - `609844` (`shadowDistance`)：`f32 = 20.0` (`0000a041`) → `35.0`
  - `609856` (`anisotropicFiltering`)：`i32 = 0` (`00000000`) → `2`
  - `609860` (`antiAliasing`)：`i32 = 0` (`00000000`) → `2`
  - `609868` (`Fantastic.vSyncCount`)：`i32 = 0` (`00000000`) → `0`

### 6. 隐私与零覆盖层审计（通过 / 含 F-03、F-05 P2）
- **零自绘大厅覆盖层**：全目录扫描 `\bOnGUI\b|GUI\.matrix|GUI\.Button|GUI\.Window` 仅命中 `WemobaLanRoomOverlay.cs:202-276`（纯物理像素局内顶部状态条，仅在 `IsOnlineGame && !MatchEndReported && BattleUitls.CurrentBattle != null` 时绘制）。
- **敏感信息扫描**：`chuxia0621` **0 命中**；`moba.920xingke.com` 与 `42.194.211.103` 仅存在于 `WemobaLanSession.cs:15,17` 与 `WemobaLanSocket.cs:39,68,260`（默认连接地址与脱敏替换）。
- **F-03（P2）**：`WemobaLanSession.cs:680` 与 `WemobaLanSocket.cs:260` 脱敏时未同时替换动态 `ServerHost` 及非空 `CreateRoomSecret`。
  - **最小修复**（`WemobaLanSession.cs:680`）：
```csharp
string safeMsg = (msg ?? "").Replace(LEGACY_SERVER_IP, "").Replace(DEFAULT_SERVER_HOST, "");
if (!string.IsNullOrEmpty(ServerHost)) safeMsg = safeMsg.Replace(ServerHost, "");
if (!string.IsNullOrEmpty(CreateRoomSecret)) safeMsg = safeMsg.Replace(CreateRoomSecret, "***");
safeMsg = safeMsg.Trim();
```
- **F-05（P2）**：`WemobaLanSession.cs:150,186` 将 `CreateRoomSecret` 明文写入 `PlayerPrefs`，仅作风险备查。

### 7. 离线人机皮肤与原生竞技场皮肤（通过）
- `WemobaPatcher.cs` `ApplyFeatureCArenaAndPveBotSkins` 将 `LocalArena18::Lineup(3)` 的 `GetUseSkinId` 分支替换为 `LanHooks::ResolveArenaLineupSkin(heroId, usePlayerSkins)`：`usePlayerSkins == true` 时保留玩家自选皮肤，`false` 时才为防守方人机分配随机非默认皮肤；离线 PVE 人机（`PVPHeroSelectCtrl::CheckStart(1)`）硬编码 `dwUsingSkin = 0` 处替换为 `PickArenaBotSkin(wID)`，不覆盖玩家自选皮肤。
