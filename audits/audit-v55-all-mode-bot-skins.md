# `v55-merged` 全模式人机随机非默认皮肤与玩家自选皮肤覆盖审计报告

- **审计对象（只读）**：
  1. 基线底盘 APK：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk` -> `assets/bin/Data/Managed/Assembly-CSharp.dll`（Mono.Cecil 逐指令 IL 反编译实证）
  2. 联机客户端补丁源码（只读核对）：`wemoba-lan/client-patch/runtime/{WemobaLanDetRandom.cs, WemobaLanSession.cs, LanHooks.cs, WemobaLanNativeRoomUI.cs}` 及 `wemoba-lan/client-patch/patcher/WemobaPatcher.cs`
  3. 联机服务端权威房间逻辑（只读核对）：`wemoba-lan/server/src/{room_manager.ts, hero_roster.ts}`
- **审计时间**：2026-12-22
- **核心审计结论速览**：
  - 在全部 **8 大模式** 中，**模式 1、2、3、4、5（人机入口）、6、8** 共 **7 个模式** 均已满足「**友方 AI + 敌方 AI 100% 随机穿非默认皮肤，且玩家本人 100% 保留自选皮肤（不被随机覆盖）**」。
  - **唯一重大漏网模式为【模式 7：离线竞技场】**：
    1. **架构替换漏网**：在 `v55-merged` 底盘中，`LocalArena18::Challenge` 与 `LocalArena18::Lineup` **全程序已无任何外部调用（0 Callers，属于被取代的死代码）**！`v55-merged` 实际生效的离线竞技场链路已被 **`GodxModesLocal::EnterArena` -> `GodxModesLocal::ArenaTeam` -> `Moba.ArenaBattleCreator::BeginCreateBattle` -> `GodxModesLocal::ArenaHeroData`** 接管。当前 `WemobaPatcher.cs` 仅修补了死代码 `LocalArena18::Lineup`，因此在 `v55-merged` 上完全未生效。
    2. **双重原皮/串皮缺陷**：
       - **缺陷 A（`GodxModesLocal::ArenaTeam`）**：在 `[40] IL_0064: pop`、`[41] IL_0065: ldc.i4.0` 处将敌方 3 名防守人机的 `SkinList[0..2]` **100% 硬编码写死为 `0`（原皮）**。
       - **缺陷 B（`GodxModesLocal::ArenaHeroData`）**：在 `[1..5] IL_0001..IL_000D` 处**彻底丢弃了 `ArenaBattleCreator::BeginCreateBattle` 传入的 `HeroDataCS::dwUsingSkin`**，直接返回玩家本地 `HeroCache::GetHeroDataByID(wID, true)` 缓存单例！导致即便修补了 `ArenaTeam` 的 `SkinList`，防守人机的随机皮肤仍会被 `ArenaHeroData` 扔掉（玩家未给该英雄穿皮肤时防守人机退回原皮 `0`；玩家给该英雄穿了皮肤时防守人机镜像穿玩家同款皮肤；若直接改单例 `dwUsingSkin` 更会污染玩家英雄仓库）。
    3. 本文第三节给出了**精确到类、方法签名、IL 指令序号与偏移（`[idx] IL_xxxx`）的最小闭环注入方案与可直接合入的 Mono.Cecil 补丁代码**。

---

## 一、全模式（8 大模式）人机随机皮肤与玩家自选皮肤覆盖对照总表

| # | 游戏模式 | 实际入口与核心开局链路（IL 实证） | 玩家本人自选皮肤保留 | 友方 AI 随机非原皮 | 敌方 AI 随机非原皮 | `v55-merged` 基线状态 | 叠加现有 `client-patch` 后状态 |
| :-: | :--- | :--- | :-: | :-: | :-: | :-: | :-: |
| **1** | **5v5 经典对战（单机 PVE，小图 1901 / 大图 1902）** | `PVPSystemCtrl::PVE5Fuc` / `BigPVE5Fuc` -> `PVPHeroSelectCtrl::singleInit` -> `HeroSelected` -> `CheckStart` (`IL_012D GodxBotRoster::Begin`) -> `GameContext::InitLocalTeam` | ✅ **100% 保留** (`CheckStart IL_009F..00AB` 写 `heroModel.heroSkin`，`GodxBotRoster::Begin IL_00A3` 从 `slot=1` 起跳) | ✅ **100% 非原皮** (`slot=1..4` 走 `GodxBotRoster::PickSkin`) | ✅ **100% 非原皮** (`slot=5..9` 走 `GodxBotRoster::PickSkin`) | ✅ **已覆盖** | ✅ **已覆盖** |
| **2** | **3v3 对战（单机 PVE）** | `PVPSystemCtrl::PVE3Fuc` (`myTeam[3]` / `enemyTeam[3]`) -> `PVPHeroSelectCtrl::CheckStart` -> `GodxBotRoster::Begin` -> `InitLocalTeam` | ✅ **100% 保留** (`slot=0` 跳过随机覆写) | ✅ **100% 非原皮** (`slot=1..2` 走 `PickSkin`) | ✅ **100% 非原皮** (`slot=3..5` 走 `PickSkin`) | ✅ **已覆盖** | ✅ **已覆盖** |
| **3** | **1v1 SOLO 对战（单机 PVE）** | `PVPSystemCtrl::PVE1Fuc` (`myTeam[1]` / `enemyTeam[1]`) -> `PVPHeroSelectCtrl::CheckStart` -> `GodxBotRoster::Begin` -> `InitLocalTeam` | ✅ **100% 保留** (`slot=0` 跳过随机覆写) | —（无友方 AI） | ✅ **100% 非原皮** (`slot=1` 走 `PickSkin`) | ✅ **已覆盖** | ✅ **已覆盖** |
| **4** | **大乱斗（单机模式，地图 1908）** | `PVPSystemCtrl::DLDPlayerFuc` (`IL_0002` 转发 `DLDTeamFuc`) / `DLDTeamFuc` (`matchType=7`, `gameType=0`) -> `PVPHeroSelectCtrl::CheckStart` -> `GodxBotRoster::Begin` | ✅ **100% 保留** (`slot=0` 取 `heroModel.heroSkin`) | ✅ **100% 非原皮** (`slot=1..4` 走 `PickSkin`) | ✅ **100% 非原皮** (`slot=5..9` 走 `PickSkin`) | ✅ **已覆盖** | ✅ **已覆盖** *(注 1)* |
| **5** | **无限火力 / 娱乐模式（地图 1913 无限火力 / 1914 克隆）** | 单机人机按钮 `PVPSystemCtrl::UnlimtTeamFuc` (`matchType=9`) / `CloneTeamFuc` (`matchType=8`，`CheckStart IL_0011..0068` 克隆全队英雄 ID) -> `CheckStart` -> `GodxBotRoster::Begin` | ✅ **100% 保留** (`slot=0` 取 `heroModel.heroSkin`，克隆队友独立随机不覆盖玩家) | ✅ **100% 非原皮** (`slot=1..4` 走 `PickSkin`) | ✅ **100% 非原皮** (`slot=5..9` 走 `PickSkin`) | ✅ **已覆盖** *(注 2)* | ✅ **已覆盖** *(注 2)* |
| **6** | **离线排位赛（`GodxRankedLocal` + `GodxBotRoster`）** | `QualifyingSystemCtrl::SingleMobaFuc` -> `GodxRankedLocal::Open` (`Default=true`) -> `EnterDefaultRoom` -> Ban/Pick 倒计时结束 `PVPHeroSelectCtrl::showTime` (`IL_0103`) -> `CheckStart(null)` -> `GodxBotRoster::Begin` | ✅ **100% 保留** (`HeroSelected` / `UseSkin` 更新 `heroModel.heroSkin`，`slot=0` 保留) | ✅ **100% 非原皮** (`slot=1..4` 走 `PickSkin`) | ✅ **100% 非原皮** (`slot=5..9` 走 `PickSkin`) | ✅ **已覆盖** | ✅ **已覆盖** |
| **7** | **离线竞技场（`GodxModesLocal` 生效 / `LocalArena18` 死代码）** | `OffLineArenaCtrl::OnShow` (`GodxModesLocal::PrepareArena`) -> `OffLineArenaPlayerItemCtrl::OnChallengeButtonClick` -> `AsyncArenaEnterRequest` -> `GodxModesLocal::EnterArena` -> `ArenaTeam` -> `ArenaBattleCreator::BeginCreateBattle` -> `GodxModesLocal::ArenaHeroData` | ⚠️ **基本保留但丢弃 `SkinList`**（`ArenaHeroData` 直接读 `HeroCache` 单例 `dwUsingSkin`，英雄 38 等经 `GetUseSkinId` 映射的皮肤会丢失） | ✅ **我方 3 进攻英雄全归玩家自选皮肤**（非随机人机） | ❌ **未覆盖！** `ArenaTeam IL_0065` 硬写 `0` 原皮，且 `ArenaHeroData IL_0001..000D` 丢弃 `dwUsingSkin` 读玩家 `HeroCache` | ❌ **漏网（原皮 `0` / 镜像玩家缓存）** | ❌ **仍漏网**（`WemobaPatcher` 仅补了死代码 `LocalArena18::Lineup`） |
| **8** | **异地联机房间（5v5 / 3v3 / 1v1 / 娱乐建房 AI 补位槽）** | `PVPSystemCtrl::*Team*` -> `WemobaLanSession` -> 服务端 `room_manager.ts::handleStartMatch` (`mulberry32(seed)` + `REAL_BOT_HERO_ROSTER`) -> `MATCH_INIT` -> 客户端 `WemobaLanDetRandom::ResolveMatchRosterDeterministically` -> `HandleMatchInit` | ✅ **100% 保留**（真人自选原皮 `0` 或非原皮 `>0` 原样透传，绝不被 AI 逻辑覆盖） | ✅ **100% 确定性随机非原皮且双端一致** | ✅ **100% 确定性随机非原皮且双端一致** | —（无联机模块） | ✅ **已覆盖（双端 0 失步）** *(注 3)* |

> - **注 1**：`WemobaPatcher.cs` 的 `H-00b`（进入离线模式前清理残留联机态 `EnsureOfflineModeClean`）目前仅挂载了 `PVE1Fuc / PVE3Fuc / PVE5Fuc / BigPVE5Fuc / QualifyingMobaFuc / QualifyingJJCFuc`，建议顺带加上 `DLDPlayerFuc / DLDTeamFuc / UnlimtTeamFuc / CloneTeamFuc`。
> - **注 2**：娱乐模式页签下，大乱斗的「开始匹配」(`DLDPlayerFuc`) 已在 `v55-merged` 内重定向至单机 `DLDTeamFuc`；而无限火力的「开始匹配」(`UnlimtPlayerFuc -> GoToPvpMoba -> NetSyncMessage::MatchPlayer`) 与克隆模式的「开始匹配」(`ClonePlayerFuc -> GoToPvpMoba -> NetSyncMessage::MatchPlayer`) 仍指向旧官服匹配发包（离线无响应），单机游玩通过同卡片旁边的「人机对战」按钮（`UnlimtTeamFuc` / `CloneTeamFuc`）进入，人机皮肤 100% 已覆盖。
> - **注 3**：联机房间默认 `FillAiBots = true`（`fill_ai = true`），服务端与客户端对所有 AI 槽位 100% 分配确定性非原皮且双端一致；仅当房主手动将房间开关切为「补人机:关」(`fill_ai = false`) 且人数不满时，`WemobaLanSession::FindRosterSlot` 的缺槽防崩兜底槽（`ai_fallback_*`）写的是 `ResolvedSkinId = 0`（如需连关人机强制缺槽兜底也穿非原皮，可在 `FindRosterSlot` 调同一确定性公式）。

---

## 二、逐模式 IL 实证拆解

### 2.1 模式 1 / 2 / 3 / 4 / 5（单机 5v5、3v3、1v1、大乱斗、无限火力、克隆大作战）与模式 6（离线排位 `GodxRankedLocal`）共用开局核心：`PVPHeroSelectCtrl::CheckStart` + `GodxBotRoster`

以上 6 个单机模式在进入战场前全部收束至 `PVPHeroSelectCtrl::CheckStart(UnityEngine.GameObject)`：
- **模式 1（5v5 单机 PVE）**：`PVPSystemCtrl::PVE5Fuc`（`IL_0089..0093`, `iMapID=1901`）与 `PVPSystemCtrl::BigPVE5Fuc`（`IL_0088..008D`, `iMapID=1902`）分配 `myTeam = new int[5]`、`enemyTeam = new int[5]`，进入 `UIEntryFun = 41` (`PVPHeroSelectCtrl`)。
- **模式 2（3v3 单机 PVE）**：`PVPSystemCtrl::PVE3Fuc`（`IL_00A2..00B3`）分配 `myTeam = new int[3]`、`enemyTeam = new int[3]`，进入 `UIEntryFun = 41`。
- **模式 3（1v1 单机 PVE）**：`PVPSystemCtrl::PVE1Fuc`（`IL_0094..00A5`）分配 `myTeam = new int[1]`、`enemyTeam = new int[1]`，进入 `UIEntryFun = 41`。
- **模式 4（大乱斗单机）**：`PVPSystemCtrl::DLDPlayerFuc`（`[2] IL_0002: call PVPSystemCtrl::DLDTeamFuc`）与 `DLDTeamFuc`（`IL_0077..00AD`, `matchType = 7`, `iMapID = 1908`, `gameType = 0`）分配 `myTeam = new int[5]`、`enemyTeam = new int[5]`，进入 `UIEntryFun = 41`。
- **模式 5（无限火力 / 克隆单机）**：
  - `PVPSystemCtrl::UnlimtTeamFuc`（`[4] IL_0008: call PVE5Fuc`，随后设 `matchType = 9`, `iMapID = 1913`）；
  - `PVPSystemCtrl::CloneTeamFuc`（`[4] IL_0008: call PVE5Fuc`，随后设 `matchType = 8`, `iMapID = 1914`）。在 `PVPHeroSelectCtrl::CheckStart` `[5..43] IL_0011..IL_0068` 中，当 `matchType == 8` 时将 `myTeam[0..4]` 统一复制为 `myTeam[0]`、将 `enemyTeam[0..4]` 统一复制为 `enemyTeam[0]`。
- **模式 6（离线排位赛 `GodxRankedLocal`）**：
  - `QualifyingSystemCtrl::SingleMobaFuc` `[5] IL_0011: call GodxRankedLocal::Open(bool)`；
  - `GodxRankedLocal::Open` 设置 `ranked = true`、`gameType = 2`、`BattleServerLogicCtrl.Default = true`（`[59] IL_0098`），调用 `PVPHeroSelectCtrl::RandomSelectHero` 与 `BattleServerLogicCtrl::EnterDefaultRoom`（`[122] IL_012B`）；
  - Ban/Pick 阶段 AI 经 `PVPHeroSelectCtrl::InternalSelect` 填满 `myTeam[1..4]` 与 `enemyTeam[0..4]`；倒计时结束时，`PVPHeroSelectCtrl::showTime()` 在 `[76..80] IL_00F7..IL_0103` 判定 `BattleServerLogicCtrl::get_Default() == true`，直接调用 `PVPHeroSelectCtrl::CheckStart(null)`，并在 `CheckStart` `[146] IL_0188` 调用 `GodxRankedLocal::StartBattle()` 切入 `MobaEntry`。

#### 关键 IL 证据 1：玩家本人 100% 保留自选皮肤
1. **选人台皮肤读取**：`PVPHeroSelectCtrl::HeroSelected` `[17] IL_0029` 调用 `UIHeroModelCtrl::UpdateHero(MBHeroData, bool, bool)`，后者在 `[34..41] IL_0063..IL_007E` 读取玩家 `MBHeroData.heroSeverData.dwUsingSkin`（由 `LocalPreferences41::RestoreSkin` / `HeroSkinMgr::UseHeroSkin` 持久化维护）并在 `[122] IL_0199` 写入 `UIHeroModelCtrl::heroSkin`；选人台切换皮肤时 `HeroSkinItem::UseSkin` 调用 `UIHeroModelCtrl::SetHeroModel`（`IL_005E`）实时刷新 `heroModel.heroSkin`。
2. **`CheckStart` 写入玩家槽并由 `GodxBotRoster::Begin` 严格跳过 `slot = 0`**：
   - `PVPHeroSelectCtrl::CheckStart` `[64..79] IL_0099..IL_00C4`：
     ```cil
     [ 64] IL_0099: ldloc.1          // i (友方下标 0..teamSize-1)
     [ 65] IL_009A: brtrue   IL_00B5 // i != 0 跳到友方 AI 分支
     [ 66] IL_009F: ldloc.2          // V_2 (玩家 HeroDataCS)
     [ 67] IL_00A0: ldarg.0
     [ 68] IL_00A1: ldfld    UIHeroModelCtrl PVPHeroSelectCtrl::heroModel
     [ 69] IL_00A6: ldfld    System.UInt32 UIHeroModelCtrl::heroSkin
     [ 70] IL_00AB: stfld    System.UInt32 MOBAProtocol.HeroDataCS::dwUsingSkin
     ```
   - `PVPHeroSelectCtrl::CheckStart` `[121..124] IL_0128..IL_0132`：
     ```cil
     [121] IL_0128: ldloc.0          // MBHeroData[] myTeamHeroes
     [122] IL_0129: ldloc    V_5     // MBHeroData[] enemyTeamHeroes
     [123] IL_012D: call     System.Void GodxBotRoster::Begin(Moba.MBHeroData[],Moba.MBHeroData[])
     [124] IL_0132: callvirt System.Void MAMI.GameContext::InitLocalTeam(Moba.MBHeroData[],Moba.MBHeroData[])
     ```
   - `GodxBotRoster::Begin(MBHeroData[] allies, MBHeroData[] enemies)` `[59..61] IL_00A3..IL_00A5`：
     ```cil
     [ 59] IL_00A3: ldc.i4.1
     [ 60] IL_00A4: stloc.2          // int slot = 1; —— 严格从 1 开始循环，绝不触碰 slot 0（allies[0] 玩家本人）！
     [ 61] IL_00A5: br       IL_0136
     ```
   - 加载界面 `PVCPlayerItem::UpdateItem` `[92..94] IL_0122..IL_0127` 调用 `GodxBotRoster::CardSkin(int fallbackSkin, bool isMe)`，而 `CardSkin` 首句 `[1..2] IL_0001: ldarg.1; IL_0002: brtrue.s IL_0018` 在 `isMe == true` 时直接返回玩家自己的 `dwUsingSkin`。

#### 关键 IL 证据 2：友方 AI + 敌方 AI 100% 随机穿非默认皮肤
- `GodxBotRoster::Begin` 对 `slot = 1 .. (allies.Length + enemies.Length - 1)`（即全部友方 AI `allies[1..]` 与全部敌方 AI `enemies[0..]`）执行 `[119..129] IL_0110..IL_012C`：
  ```cil
  [119] IL_0110: ldsfld   System.Int32[] GodxBotRoster::skins
  [120] IL_0115: ldloc.2
  [121] IL_0116: ldloc.s  V_5
  [122] IL_0118: call     System.Int32 GodxBotRoster::PickSkin(Moba.MBHeroData)
  [123] IL_011D: stelem.i4
  [124] IL_011E: ldloc.s  V_5
  [125] IL_0120: callvirt MOBAProtocol.HeroDataCS Moba.MBHeroData::get_heroSeverData()
  [126] IL_0125: ldsfld   System.Int32[] GodxBotRoster::skins
  [127] IL_012A: ldloc.2
  [128] IL_012B: ldelem.i4
  [129] IL_012C: stfld    System.UInt32 MOBAProtocol.HeroDataCS::dwUsingSkin
  ```
- `GodxBotRoster::PickSkin(MBHeroData)`（`[26..109] IL_002E..IL_00D2`）遍历 `HeroConfig.astSkinList`，过滤掉 `si == null || si.iSkinID <= 0 || si.iSkinID == HeroConfig.stDefaultSkin.iSkinID || HeroSkinMgr.GetSkinDesc(si.iSkinID) == null`，并用 `UnityEngine.Random::Range(0, ++validCount) == 0` 等概率蓄水池抽样。
- 人机英雄池由 `PVPHeroSelectCtrl::RandomSelectHero`（`[27] IL_0069: call HeroCache::HasRosterPortrait(int32)`）限定在 56 名正式可玩英雄内（与 `hero_roster.ts` 实证表完全一致，每名英雄均拥有 1~4 款非原皮皮肤且 `HeroSkinDesc` 非空），因此 `PickSkin` 返回值 **100% 为非默认皮肤 ID（`> 0` 且 `!= defaultSkinId`）**，随后被 `GameContext::InitLocalTeam`（`[58..72] IL_00A7..IL_00D5` 蓝方、`IL_0314..IL_0342` 红方）写入 `BattleHeroCreationParams.skinId` 并在局内渲染生效。

---

### 2.2 模式 7：离线竞技场（`LocalArena18` vs `GodxModesLocal`）—— 漏网根因全链路 IL 实证

1. **`LocalArena18::Challenge` / `LocalArena18::Lineup` 在 `v55-merged` 中已成无调用的死代码**：
   - 全程序扫描 `Assembly-CSharp.dll` 所有方法体指令，`LocalArena18` 仅有 `Offline()`、`Valid(int)`、`Filter(...)`、`PickData(...)` 被调用；**`LocalArena18::Challenge` 与 `LocalArena18::Lineup` 外部调用数为 `0`**。
   - `v55-merged` 离线竞技场真实调用链为：
     - `OffLineArenaCtrl::OnShow` `[0] IL_0000` -> `call System.Void GodxModesLocal::PrepareArena()`
     - `OffLineArenaPlayerItemCtrl::OnChallengeButtonClick` `[38] IL_007E` -> `callvirt System.Void NetSyncMessage::AsyncArenaEnterRequest(System.UInt64)`
     - `NetSyncMessage::AsyncArenaEnterRequest` `[1] IL_0001` -> `call System.Void GodxModesLocal::EnterArena(System.UInt64)`
     - `GodxModesLocal::EnterArena`：
       - `[85..88] IL_00D7..IL_00E2`：`BattleServerLogicCtrl.stTeamA = GodxModesLocal.ArenaTeam(attackHeroes, RoleInfoCache.playerID)`（我方 3 名进攻英雄）
       - `[89..92] IL_00E7..IL_00EE`：`BattleServerLogicCtrl.stTeamB = GodxModesLocal.ArenaTeam(defendHeroes, rivalRoleId)`（敌方 3 名防守人机）

2. **第一处实锤漏网点：`GodxModesLocal::ArenaTeam(List<int>, ulong)` 硬编码防守人机 `SkinList[i] = 0`**：
   ```cil
   // METHOD: MOBAProtocol.CSTeam GodxModesLocal::ArenaTeam(System.Collections.Generic.List`1<System.Int32>,System.UInt64)
   [ 29] IL_0041: ldloc.1
   [ 30] IL_0042: ldfld        System.Int32[] MOBAProtocol.CSTeamPlayer::SkinList
   [ 31] IL_0047: ldloc.2
   [ 32] IL_0048: ldarg.0
   [ 33] IL_0049: ldloc.2
   [ 34] IL_004A: callvirt     !0 System.Collections.Generic.List`1<System.Int32>::get_Item(System.Int32) // 栈: [SkinList, i, heroId]
   [ 35] IL_004F: ldarg.1
   [ 36] IL_0050: call         System.UInt64 Moba.RoleInfoCache::get_playerID()
   [ 37] IL_0055: bne.un       IL_0064                                              // 防守人机 arg1 != playerID -> 跳转 IL_0064
   [ 38] IL_005A: call         System.Int32 HeroSkinMgr::GetUseSkinId(System.Int32) // 我方进攻英雄 -> 取玩家自选皮肤
   [ 39] IL_005F: br           IL_0066
   [ 40] IL_0064: pop                                                               // ❌ 弹出 heroId！
   [ 41] IL_0065: ldc.i4.0                                                          // ❌ 硬塞 0（默认原皮）！
   [ 42] IL_0066: stelem.i4                                                         // SkinList[i] = 0
   ```

3. **第二处实锤漏网点：`GodxModesLocal::ArenaHeroData(HeroDataCS)` 丢弃 `HeroDataCS::dwUsingSkin`**：
   在 `ArenaEntry` 场景启动时，`Moba.ArenaBattleCreator::BeginCreateBattle` 先把 `stTeamA.astPlayerList[0].SkinList[i]` 和 `stTeamB.astPlayerList[0].SkinList[i]` 拷入新建的 `HeroDataCS::dwUsingSkin`（蓝方 `[37] IL_0060`、红方 `[82] IL_00C9`），随即调用 `[41] IL_0069` / `[86] IL_00D4` `GodxModesLocal::ArenaHeroData(HeroDataCS)`：
   ```cil
   // METHOD: Moba.MBHeroData GodxModesLocal::ArenaHeroData(MOBAProtocol.HeroDataCS)
   [  0] IL_0000: nop
   [  1] IL_0001: ldarg.0
   [  2] IL_0002: ldfld        System.UInt16 MOBAProtocol.HeroDataCS::wID
   [  3] IL_0007: ldc.i4.1
   [  4] IL_0008: call         Moba.MBHeroData Moba.HeroCache::GetHeroDataByID(System.Int32,System.Boolean)
   [  5] IL_000D: call         Moba.MBHeroData LoadingArtwork::GetAdventureHeroData(Moba.MBHeroData)
   [  6] IL_0012: stloc.0
   [  7] IL_0013: br.s         IL_0015
   [  8] IL_0015: ldloc.0
   [  9] IL_0016: ret
   ```
   - `LoadingArtwork::GetAdventureHeroData(MBHeroData)` 在 `[7..17] IL_000D..IL_0029` 中只要发现 `mb.heroSeverData.stAttrData.wLevel > 0`，就**原样返回 `HeroCache` 里的玩家单例 `mb`**，完全无视 `ArenaHeroData` 入参 `arg0.dwUsingSkin`！
   - 随后 `BeginCreateBattle` `[108] IL_0114` 调用 `GameContext::InitLocalTeam` 从返回的 `mb.heroSeverData.dwUsingSkin` 提取 `BattleHeroCreationParams.skinId`，最终传给 `GodxModesLocal::CreateArenaTeam` `[424..425] IL_03D3..IL_03D8` (`BattleTeam::CreateHero(..., skinId)`)。
   - **后果**：
     1. 敌方 3 名防守人机在 `v55-merged` 下若对应英雄玩家未装备皮肤则必为 **`skinId = 0`（原皮）**，若玩家自己给该英雄装备了某皮肤则防守人机**错误穿玩家同款皮肤**；
     2. 哪怕修补了 `GodxModesLocal::ArenaTeam` 的 `SkinList`，若不修补 `GodxModesLocal::ArenaHeroData`，随机出的防守人机皮肤依然在 `ArenaHeroData` 处被 100% 丢弃！

---

### 2.3 模式 8：异地联机房间（5v5 / 3v3 / 1v1 / 娱乐建房 AI 人机槽位）确定性与防失步核查

1. **全建房按钮覆盖**：`WemobaPatcher.cs` (`ApplyFeatureAHooks` `H-00c`) 将 `Team1Fuc` (`1v1`)、`Team3Fuc` (`3v3`)、`CreateMobaTeam / TeamMobaFuc` (`5v5` 小图 `1901`)、`BigCreateMobaTeam / BigTeamMobaFuc / DLDCreateTeam / CloneCreateTeam / UnlimtCreateTeam` (`5v5` 大图 `1902`) 全部接管至 `WemobaLanSession`。
2. **服务端权威确定性分配（`wemoba-lan/server/src/room_manager.ts` `handleStartMatch` 第 745~825 行）**：
   - 服务端生成 32 位 `randomSeed`，用确定性 `mulberry32(randomSeed)` 为所有空槽补齐 `isAi = true` 的人机槽位：从 `REAL_BOT_HERO_ROSTER`（56 名真机实证英雄，每名英雄 `nonDefaultSkins.length >= 1` 且不含 `defaultSkinId`）抽取不重复英雄及 `nonDefaultSkins[skinIdx]`，随 `MATCH_INIT` 一次性广播给所有客户端。
   - 真人玩家槽位（`!existing.isAi`）严格保留玩家上报的 `heroId` 与 `skinId`（包括玩家主动选择的 `skinId == 0` 原皮或任意非原皮）。
3. **客户端双端一致二次校验与兜底（`WemobaLanDetRandom.ResolveMatchRosterDeterministically` 第 312~389 行）**：
   - **真人保护**：`if (slot.SkinId == 0 && !slot.IsAi) slot.ResolvedSkinId = 0;`；若 `slot.SkinId > 0 && IsValidSkinForHero(...)` 则 `slot.ResolvedSkinId = slot.SkinId;`。玩家自选皮肤 100% 保留。
   - **AI 非默认皮肤确定性保底**：若任何 AI 槽位 `SkinId <= 0` 或本地校验未命中，客户端**不使用 `UnityEngine.Random`、也不读取本地玩家 `GetOwnSkinList()`**，而是基于双端一致的静态 `ResDB`（`ResolveHeroSkins(ResolvedHeroId)`，下标 `0` 为原皮 `0`，下标 `1..Count-1` 全为合法非原皮）执行纯函数哈希：
     ```csharp
     uint sMix = Mix32(init.RandomSeed ^ ((uint)(slot.Slot + 17) * 0x85EBCA6Bu) ^ (uint)slot.SkinId);
     int nonDefIdx = 1 + (int)(sMix % (uint)(skins.Count - 1));
     slot.ResolvedSkinId = skins[nonDefIdx].SkinId;
     ```
   - `WemobaLanSession.HandleMatchInit`（第 683~716 行）直接用 `ResolvedSkinId` 构建独立 `HeroDataCS` 并传入 `ctx.InitLocalTeam(blueHeroes, redHeroes)`（不经过单机 `GodxBotRoster::Begin`）。
   - **双端一致性结论**：给定同一 `MATCH_INIT`，房间内所有客户端计算出的每个槽位 `(ResolvedHeroId, ResolvedSkinId)` **100% 逐位相等**，不会因皮肤模型/技能动作帧差异引发任何 Lockstep 不同步。

---

## 三、漏网模式（模式 7：离线竞技场）精确最小补丁方案

### 3.1 补丁设计原则
1. **双点闭环**：同时修补 `GodxModesLocal::ArenaTeam`（为防守人机写入随机非原皮 `SkinList[i]`，且对我方进攻英雄优先读玩家真实 `dwUsingSkin` 避免英雄 38 被 `GodxLocalSkin::UseId` 强制锁死 `65500`）与 `GodxModesLocal::ArenaHeroData`（将 `arg0.dwUsingSkin` 注入克隆后的独立 `MBHeroData`，**绝不原地修改 `HeroCache` 里的玩家单例 `HeroDataCS`**，防止防守人机的随机皮肤污染玩家自己的英雄皮肤设置！），并保留 `LocalArena18::Lineup` 兼容修补。
2. **严守 `client-patch` 红线**：`LanHooks` 新增跳板方法 100% 为 `public static` **非泛型**方法（零跨模块 `MethodSpec`、零 `.NET 4.x` 引用、零 `OnGUI`、零日志刷屏）。

---

### 3.2 目标 IL 精确位置对照（基于 `v55-merged` `Assembly-CSharp.dll`）

#### 注入点 1：`GodxModesLocal::ArenaTeam(System.Collections.Generic.List`1<System.Int32>, System.UInt64)`
- **原始 IL（指令序号 `[32..42]`，偏移 `IL_0048..IL_0066`）**：
  ```cil
  [ 32] IL_0048: ldarg.0
  [ 33] IL_0049: ldloc.2
  [ 34] IL_004A: callvirt     !0 System.Collections.Generic.List`1<System.Int32>::get_Item(System.Int32) // 栈: [SkinList, V_2, heroId]
  [ 35] IL_004F: ldarg.1
  [ 36] IL_0050: call         System.UInt64 Moba.RoleInfoCache::get_playerID()
  [ 37] IL_0055: bne.un       IL_0064
  [ 38] IL_005A: call         System.Int32 HeroSkinMgr::GetUseSkinId(System.Int32)
  [ 39] IL_005F: br           IL_0066
  [ 40] IL_0064: pop
  [ 41] IL_0065: ldc.i4.0
  [ 42] IL_0066: stelem.i4
  ```
- **最小注入后 IL（仅原地替换 `[38]`、`[40]`、`[41]`，连跳转目标 `IL_0064` / `IL_0066` 都无需移动，栈深 100% 一致）**：
  ```cil
  [ 32] IL_0048: ldarg.0
  [ 33] IL_0049: ldloc.2
  [ 34] IL_004A: callvirt     !0 System.Collections.Generic.List`1<System.Int32>::get_Item(System.Int32) // 栈: [SkinList, V_2, heroId]
  [ 35] IL_004F: ldarg.1
  [ 36] IL_0050: call         System.UInt64 Moba.RoleInfoCache::get_playerID()
  [ 37] IL_0055: bne.un       IL_0064
  [ 38] IL_005A: call         System.Int32 WemobaLan.LanHooks::ResolvePlayerSelectedSkin(System.Int32)   // 进攻方：100% 保留玩家自选皮肤
  [ 39] IL_005F: br           IL_0066
  [ 40] IL_0064: nop                                                                                     // 防守人机：保留栈顶 heroId
  [ 41] IL_0065: call         System.Int32 WemobaLan.LanHooks::PickArenaBotSkin(System.Int32)            // 防守人机：随机非默认皮肤
  [ 42] IL_0066: stelem.i4
  ```
  *(注：若在 `[38]` 保持原 `HeroSkinMgr::GetUseSkinId(int32)` 亦可，仅替换 `[40]->nop`、`[41]->call PickArenaBotSkin` 仅需改动 2 条指令；将 `[38]` 一并换为优先读 `HeroDataCS.dwUsingSkin` 的 `ResolvePlayerSelectedSkin` 还能额外修复英雄 38 斗战神被 `GodxLocalSkin::UseId` 硬锁 `65500` 无法切回其他皮肤的问题。)*

#### 注入点 2：`GodxModesLocal::ArenaHeroData(MOBAProtocol.HeroDataCS)`
- **原始 IL（指令序号 `[0..9]`，偏移 `IL_0000..IL_0016`）**：
  ```cil
  [  0] IL_0000: nop
  [  1] IL_0001: ldarg.0
  [  2] IL_0002: ldfld        System.UInt16 MOBAProtocol.HeroDataCS::wID
  [  3] IL_0007: ldc.i4.1
  [  4] IL_0008: call         Moba.MBHeroData Moba.HeroCache::GetHeroDataByID(System.Int32,System.Boolean)
  [  5] IL_000D: call         Moba.MBHeroData LoadingArtwork::GetAdventureHeroData(Moba.MBHeroData)
  [  6] IL_0012: stloc.0
  [  7] IL_0013: br.s         IL_0015
  [  8] IL_0015: ldloc.0
  [  9] IL_0016: ret
  ```
- **最小注入后 IL（在 `[6] stloc.0` 前插入 `ldarg.0; call LanHooks::ApplyArenaHeroSkinIsolated(MBHeroData, HeroDataCS)`）**：
  ```cil
  [  0] IL_0000: nop
  [  1] IL_0001: ldarg.0
  [  2] IL_0002: ldfld        System.UInt16 MOBAProtocol.HeroDataCS::wID
  [  3] IL_0007: ldc.i4.1
  [  4] IL_0008: call         Moba.MBHeroData Moba.HeroCache::GetHeroDataByID(System.Int32,System.Boolean)
  [  5] IL_000D: call         Moba.MBHeroData LoadingArtwork::GetAdventureHeroData(Moba.MBHeroData)
  [  +]        : ldarg.0
  [  +]        : call         Moba.MBHeroData WemobaLan.LanHooks::ApplyArenaHeroSkinIsolated(Moba.MBHeroData,MOBAProtocol.HeroDataCS)
  [  6]        : stloc.0
  [  8]        : ldloc.0
  [  9]        : ret
  ```

---

### 3.3 最小补丁完整代码（供合入 `client-patch`）

#### 1. `wemoba-lan/client-patch/runtime/LanHooks.cs` 新增 2 个非泛型静态跳板方法
```csharp
        public static int ResolvePlayerSelectedSkin(int heroId)
        {
            if (heroId <= 0) return 0;
            try
            {
                MBHeroData hd = HeroCache.GetHeroDataByID(heroId, false);
                if (hd != null && hd.heroSeverData != null && hd.heroSeverData.dwUsingSkin > 0u)
                {
                    return (int)hd.heroSeverData.dwUsingSkin;
                }
            }
            catch
            {
            }
            return HeroSkinMgr.GetUseSkinId(heroId);
        }

        public static MBHeroData ApplyArenaHeroSkinIsolated(MBHeroData baseHero, HeroDataCS reqCs)
        {
            if (reqCs == null) return baseHero;
            try
            {
                HeroDataCS cloned = new HeroDataCS();
                if (baseHero != null && baseHero.heroSeverData != null)
                {
                    HeroDataCS src = baseHero.heroSeverData;
                    HeroCache.CopyHeroDataOne(ref cloned, ref src);
                }
                else
                {
                    cloned.wID = reqCs.wID;
                    if (cloned.stAttrData != null)
                    {
                        cloned.stAttrData.wLevel = 1;
                        if (baseHero != null && baseHero.HeroConfig != null)
                        {
                            cloned.stAttrData.bStar = baseHero.HeroConfig.bDefaultStar;
                        }
                    }
                }
                cloned.wID = reqCs.wID;
                cloned.dwUsingSkin = reqCs.dwUsingSkin;
                return MBHeroData.CreateHeroDataBySeverData(cloned);
            }
            catch
            {
                return baseHero;
            }
        }
```

#### 2. `wemoba-lan/client-patch/patcher/WemobaPatcher.cs`（在 `ApplyFeatureCArenaAndPveBotSkins` 内追加 `GodxModesLocal` 两处注入）
```csharp
            MethodReference resolvePlayerSelectedSkin = ImportHook(mod, hooksType, "ResolvePlayerSelectedSkin", 1);
            MethodReference applyArenaHeroSkinIsolated = ImportHook(mod, hooksType, "ApplyArenaHeroSkinIsolated", 2);

            TypeDefinition godxModes = mod.GetType("GodxModesLocal");
            if (godxModes != null)
            {
                // 1b. v55-merged active Arena lineup builder: GodxModesLocal::ArenaTeam(List<int>, ulong)
                //     Target [37..42] IL_0055..IL_0066:
                //       bne.un IL_0064
                //       call HeroSkinMgr::GetUseSkinId(int32) -> ResolvePlayerSelectedSkin(int32)
                //       br IL_0066
                //       pop; ldc.i4.0                         -> nop; call PickArenaBotSkin(int32)
                //       stelem.i4
                MethodDefinition arenaTeam = RequireMethod(godxModes, "ArenaTeam", 2);
                ExpandShortBranches(arenaTeam.Body);
                var atIns = arenaTeam.Body.Instructions;
                bool patchedArenaTeam = false;
                for (int i = 0; i + 4 < atIns.Count; i++)
                {
                    MethodReference mr = atIns[i].Operand as MethodReference;
                    if (atIns[i].OpCode == OpCodes.Call &&
                        mr != null &&
                        mr.Name == "GetUseSkinId" &&
                        atIns[i + 1].OpCode == OpCodes.Br &&
                        atIns[i + 2].OpCode == OpCodes.Pop &&
                        atIns[i + 3].OpCode == OpCodes.Ldc_I4_0 &&
                        atIns[i + 4].OpCode == OpCodes.Stelem_I4)
                    {
                        atIns[i].Operand = resolvePlayerSelectedSkin;
                        atIns[i + 2].OpCode = OpCodes.Nop;
                        atIns[i + 2].Operand = null;
                        atIns[i + 3].OpCode = OpCodes.Call;
                        atIns[i + 3].Operand = pickArenaBotSkin;
                        patchedArenaTeam = true;
                        break;
                    }
                }
                if (!patchedArenaTeam)
                {
                    throw new InvalidOperationException("Expected SkinList branch pattern not found in GodxModesLocal::ArenaTeam");
                }

                // 1c. v55-merged active Arena MBHeroData materializer: GodxModesLocal::ArenaHeroData(HeroDataCS)
                //     Preserve reqCs.dwUsingSkin in an isolated MBHeroData clone without mutating HeroCache singletons.
                MethodDefinition arenaHeroData = RequireMethod(godxModes, "ArenaHeroData", 1);
                ExpandShortBranches(arenaHeroData.Body);
                var ahdIns = arenaHeroData.Body.Instructions;
                bool patchedArenaHeroData = false;
                for (int i = 0; i < ahdIns.Count; i++)
                {
                    MethodReference mr = ahdIns[i].Operand as MethodReference;
                    if (ahdIns[i].OpCode == OpCodes.Call && mr != null && mr.Name == "GetAdventureHeroData")
                    {
                        ILProcessor ahdIl = arenaHeroData.Body.GetILProcessor();
                        Instruction ldReq = ahdIl.Create(OpCodes.Ldarg_0);
                        Instruction callApply = ahdIl.Create(OpCodes.Call, applyArenaHeroSkinIsolated);
                        ahdIl.InsertAfter(ahdIns[i], ldReq);
                        ahdIl.InsertAfter(ldReq, callApply);
                        patchedArenaHeroData = true;
                        break;
                    }
                }
                if (!patchedArenaHeroData)
                {
                    throw new InvalidOperationException("Expected GetAdventureHeroData call not found in GodxModesLocal::ArenaHeroData");
                }
            }
```

#### 3. 附：若需纯 `Assembly-CSharp.dll` 自包含修补（不依赖 `WemobaLanRuntime.dll` 时）
若在纯离线单 DLL 场景下修补 `GodxModesLocal`：
- `GodxModesLocal::ArenaTeam` 的 `[40] IL_0064: pop; [41] IL_0065: ldc.i4.0` 直接替换为：
  ```cil
  ldc.i4.0
  call Moba.MBHeroData Moba.HeroCache::GetHeroDataByID(System.Int32, System.Boolean)
  call System.Int32 GodxBotRoster::PickSkin(Moba.MBHeroData)
  ```
- `GodxModesLocal::ArenaHeroData` 在取得 `baseHero` 后新建 `HeroDataCS`，调用 `Moba.HeroCache::CopyHeroDataOne(HeroDataCS&, HeroDataCS&)` 拷贝 `baseHero.heroSeverData`，再赋 `cloned.dwUsingSkin = arg0.dwUsingSkin` 并返回 `Moba.MBHeroData::CreateHeroDataBySeverData(cloned)`。
