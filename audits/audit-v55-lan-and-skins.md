# `v55-merged` 异地联机、3D 选人皮肤「使用」、红方 180° 视角/血条与隐私隔离只读深度审计报告

- **审计时间**：2026-12-22
- **审计底盘**：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk`（`Assembly-CSharp.dll` 完整反编译 `1,773,911` 行 CIL，0 错误）
- **审阅补丁范围**：`wemoba-lan/client-patch/runtime/{WemobaLanNativeRoomUI.cs,WemobaLanSession.cs,WemobaLanLockstepDriver.cs,WemobaLanRoomOverlay.cs,WemobaHomeBgSwitcher.cs,LanHooks.cs}` 及配套 `LanProtocol.cs`、`WemobaLanDetRandom.cs`、`WemobaLanSocket.cs`、`patcher/WemobaPatcher.cs`
- **审计原则**：**100% 严格只读**（未改动 `client-patch/` 与任何 APK，未扫描 `.bytes`/`sharedassets*` 大包，临时目录 `/tmp/v55_audit` 已彻底清理）

---

## 总体结论速览

| 核查专题 | 结论等级 | 核心结论摘要 |
| --- | --- | --- |
| 1. `GodxLocalSkin` ↔ `HeroSkinItem::UseSkin` 兼容 | **P1 × 1（英雄 `#38` 特例）**，其余 100% 正常 | `GodxLocalSkin` **非全英雄状态表**，仅为英雄 `HeroId = 38`（`0x26`）注入自定义皮肤 `SkinId = 65500`（`0xFFDC`）。99% 常规英雄点「使用」完全正常；**唯独英雄 `#38` 因 `GodxLocalSkin::UseId` 无条件返回 `65500`，导致点「使用」切换其原版皮肤后卡片回跳「使用中=65500」，且选 `65500` 进联机时被 `IsValidSkinForHero` 过滤改穿其他皮肤**。 |
| 2. 红方 180° 官方视角 + 血条/小地图/防御塔颜色 | **100% 通过（0 问题）** | `PVCMobaBattle::InitBattleCamera` 与全部 6 处 `ldc.i4.1; stfld GameContext::battleTeamType` 字节码与 V54 **逐指令 100% 一致**；红方开局 100% 实例化 `Battle_Camera_Red*`（含 `_HD`）、小地图翻转及本机绿血条/友军蓝血条/敌军红血条。 |
| 3. 联机房间 ↔ `GodxRankedLocal` / `GodxBotRoster` 隔离 | **冷启直进联机安全；P1 × 2（先单机后联机跨局残留污染）** | **冷启直接联机**：`CheckStart` 被 `OnHeroSelectConfirm` 拦截 + `HandleMatchInit` 独立直连 `MobaEntry`，`GodxBotRoster::Begin` 永不触发，**2~10 号好友局内模型皮肤与头顶昵称 100% 不被覆盖**。<br>**先打一把离线 PVE/排位再进联机（跨局残留）**：`GodxBotRoster.names/skins/borders` 静态数组未清空，会污染联机 **Loading 加载页 2~10 号立绘/边框** 与 **局后结算战绩表 2~10 号好友昵称**！ |
| 4. 隐私与零悬浮窗复查 | **100% 通过（0 暴露 / 0 `OnGUI`）** | 全仓 `chuxia0621` **0 命中**；`moba.920xingke.com` 与 `42.194.211.103` 仅在底层默认常量/旧配置迁移与 `SanitizeError` 脱敏替换（`***`）中出现，UI/Toast/报错 **零暴露**；`client-patch/runtime/*.cs` **零 `OnGUI(` 悬浮窗**。 |

---

## 一、`GodxLocalSkin` ↔ `HeroSkinItem::UseSkin` 深度字节码核查

### 1.1 `v55-merged` 中 4 个核心皮肤方法的实际 IL 改写实证

反编译 `v55-merged` `Assembly-CSharp.dll` 证实，`v55-merged` 的皮肤持久化拆分为 **`LocalPreferences41`**（通用全皮肤 PlayerPrefs 存储）与 **`GodxLocalSkin`**（**仅针对英雄 `HeroId = 0x26 (38)` 注入自定义皮肤 `SkinId = 0xFFDC (65500)`**）：

1. **`HeroSkinItem::UseSkin(GameObject)`（RVA `0x171280`）**：
   - **未被 `GodxLocalSkin` 改写**，保持原版逻辑：
     - `fromType == 2` 且 `BattleServerLogicCtrl.Default == true`：校验 `HeroSkinMgr.HasSkinById` → `heroModel.SetHeroModel(skinDesc)` → 写 `stTeamA.astPlayerList[0].SkinList[0]` → 遍历 `HeroSkinMgr.skinItemList` 调 `SetUseInCombat(skinId)` → 调 `HeroSkinMgr.UseHeroSkin(heroId, skinId)`。
     - `fromType == 2` 且 `BattleServerLogicCtrl.Default == false`（联机 3D 选人走此状态！）：原版仅调用 `NetSyncMessage.Inst.BattleSVRChoseSkinReq(heroId, skinId)`（离线无官服回包，若不拦截则 3D 模型与卡片均不刷新）。
     - `fromType != 2`（大厅英雄详情页）：校验 `HeroCache.GetHeroDataByID` 后调用 `HeroSkinMgr.UseHeroSkin(heroId, skinId)`。
   - **我们的拦截器有效性**：`WemobaPatcher` 在 `HeroSkinItem::UseSkin` 入口织入 `PrependBoolInterceptVoid(..., LanHooks::OnHeroSkinItemUse)`，接管全部 `isTop == true` 的「使用」点击，彻底绕开了 `BattleServerLogicCtrl.Default == false` 时无回包死锁。
2. **`HeroSkinMgr::UseHeroSkin(int32 wHeroId, int32 wSkinId)`（RVA `0x1721f4`）**：
   - **未被 `GodxLocalSkin` 改写，而是被 `LocalPreferences41` 改写**：
     - `IL_0002`: `call void LocalPreferences41::SaveSkin(wHeroId, wSkinId)`（写入 `PlayerPrefs["qmcs.offline.skin." + hero]`，允许范围 `0..65535`）。
     - `IL_0009`: `call bool HeroSkinMgr::HasSkinById(wHeroId, wSkinId)`。
     - `IL_0051..0053`: `ldarg.1; conv.u2; stfld uint32 HeroDataCS::dwUsingSkin`（随后 `IL_0059..00ab` 原版发包指令被清零为 `nop`）。
3. **`HeroSkinMgr::GetUseSkinId(int32 heroId)`（RVA `0x172338`）**：
   - 在全部 3 个 `ret` 返回出口前（`IL_001b`、`IL_0058`、`IL_0075`）均织入了 `call int32 GodxLocalSkin::UseId(int32 original, int32 hero)`。
   - **`GodxLocalSkin::UseId`（RVA `0x3749f0`）真实字节码**：
     ```cil
     IL_0001: ldarg.1          // hero
     IL_0002: ldc.i4.s 0x26    // 38
     IL_0004: beq.s IL_0009
     IL_0006: ldarg.0          // hero != 38: 原样返回 dwUsingSkin / stDefaultSkin
     IL_0007: br.s IL_000e
     IL_0009: ldc.i4 65500     // hero == 38: 无视传入值，永远硬编码返回 65500！
     ```
4. **`HeroSkinMgr::IsPlayerHaveSkin(int32 skinID)`（RVA `0x171c28`）与 `HasSkinById(int32, int32)`（RVA `0x172314`）**：
   - `IsPlayerHaveSkin` 在末尾 `IL_00fe` 调用 `GodxLocalSkin::AddOwnership(original, skinId)`（当 `skinId == 65500` 时强制返回 `true`）。
   - `HasSkinById` 被改写为 `ldc.i4.1; call bool GodxLocalSkin::CheckLocal(true, heroId, skinId)` —— 因为第 1 参数恒传 `true`（`IL_0000: ldc.i4.1`），`CheckLocal` 在 `IL_0002: brtrue.s IL_0017` 直接短路恒返回 `true`（全皮肤解锁）。

### 1.2 兼容性判定与发现的唯一冲突（**[P1-1]** 英雄 `#38` 皮肤特例）

- **对除 `#38` 以外的所有英雄（100% 兼容）**：
  `HandleHeroSkinItemUse` 先调用 `HeroSkinMgr.UseHeroSkin(item.heroId, item.skinId)`（持久化 `qmcs.offline.skin.<heroId>` 并写 `dwUsingSkin`），随后更新 `heroModel.SetHeroModel(item.skinDesc)` + `heroModel.heroSkin = (uint)item.skinId`，再对 `HeroSkinMgr.skinItemList` 调用 `SetUseInCombat(item.skinId)` -> `UpdateCtrls()`（`IL_0177` 调 `GetUseSkinId` 返回刚写入的 `item.skinId`，UI 立即翻转显示「使用中」），同时向联机房间同步 `RequestSelectHero`，进局后 `HandleMatchInit` 直接写 `hcs.dwUsingSkin = (uint)skinId` 并由 `ActorDisplayCtrl::GetReplaceSkinRoleModelPath` 通过 `GodxLocalSkin::SkinDescFromDb` 加载皮肤模型，**全链路闭环无冲突**。
- **发现冲突 `[P1-1]`：英雄 `#38`（齐天大圣）的 `GodxLocalSkin.UseId` 硬编码劫持与联机 `65500` 校验失败**：
  1. **UI 状态错乱**：当玩家查看英雄 `#38` 并对它的**原版皮肤**（例如 `10381` / `10382`）点击「使用」时，虽然 3D 舞台模型切换为该原版皮肤且 `dwUsingSkin` 已更新，但紧接着 `card.SetUseInCombat(item.skinId)` 触发 `HeroSkinItem::UpdateCtrls()`（`IL_0170..0184`），后者用 `HeroSkinMgr.GetUseSkinId(38) == card.skinId` 重新覆盖 `this.useInPvp`！由于 `GodxLocalSkin::UseId(_, 38)` **无条件硬编码返回 `65500`**，导致刚点的原版皮肤按钮依然显示「使用」，而 `65500` 卡片永远霸占「使用中」标签。
  2. **联机进局脱皮**：若玩家在联机选人中为英雄 `#38` 选择了 `65500` 皮肤，开局执行 `WemobaLanDetRandom.ResolveMatchRosterDeterministically` 时调用 `IsValidSkinForHero(38, 65500)`（`WemobaLanDetRandom.cs:204-226`）。该方法遍历 `hd.HeroConfig.astSkinList`，而 `65500` 仅在 `HeroSkinMgr::GetShowSkinList` 调用 `GodxLocalSkin::AddSkinArray` 时动态拼接到临时数组，**不在原始 `HeroConfig.astSkinList` 内**，导致 `IsValidSkinForHero(38, 65500)` 返回 `false`，联机开局时玩家选中的 `65500` 被强制替换成了另一款随机皮肤！

#### `[P1-1]` 精确最小修复代码
1. **`WemobaPatcher.cs`（修正 `GodxLocalSkin::UseId`：仅在 `original <= 0` 未指定皮肤时兜底 `65500`，尊重玩家显式选中的 `dwUsingSkin`）**：
```csharp
// 在 StripGodxLocalSkinLogSpam(mod) 末尾追加 10 行：修复 GodxLocalSkin::UseId 硬编码覆盖英雄 38 其他皮肤的问题
MethodDefinition useIdMd = RequireMethod(skinType, "UseId", 2);
useIdMd.Body.Variables.Clear();
useIdMd.Body.InitLocals = false;
useIdMd.Body.Instructions.Clear();
ILProcessor uidIl = useIdMd.Body.GetILProcessor();
Instruction retOrig = uidIl.Create(OpCodes.Ldarg_0);
uidIl.Append(uidIl.Create(OpCodes.Ldarg_1));
uidIl.Append(uidIl.Create(OpCodes.Ldc_I4, 38));
uidIl.Append(uidIl.Create(OpCodes.Bne_Un, retOrig));
uidIl.Append(uidIl.Create(OpCodes.Ldarg_0));
uidIl.Append(uidIl.Create(OpCodes.Ldc_I4_0));
uidIl.Append(uidIl.Create(OpCodes.Bgt, retOrig));
uidIl.Append(uidIl.Create(OpCodes.Ldc_I4, 65500));
uidIl.Append(uidIl.Create(OpCodes.Ret));
uidIl.Append(retOrig);
uidIl.Append(uidIl.Create(OpCodes.Ret));
```
2. **`WemobaLanDetRandom.cs`（`IsValidSkinForHero` 放行 `HeroSkinMgr.GetSkinDesc(skinId)` 已注册的 `v55-merged` 本地扩展皮肤 `65500`）**：
```csharp
// WemobaLanDetRandom.cs: IsValidSkinForHero 开头增加 GodxLocalSkin (38 -> 65500) 合法判定（要求所有联机端同为 v55-merged 底盘）
if (heroId == 38 && skinId == 65500 && HeroSkinMgr.GetSkinDesc(65500) != null) return true;
```

---

## 二、红方 180° 官方视角 + 血条/小地图/防御塔颜色核查

经逐字节比对 `v55-merged` `Assembly-CSharp.dll` IL，**100% 与 V54 一致，零偏差、零遗漏**：

1. **`Moba.BattleTeamType` 枚举值核实**：
   - `TeamType_Red = 0`、`TeamType_Blue = 1`、`TeamType_White = 2`、`InValid = -1`。
2. **`PVCMobaBattle::InitBattleCamera()`（RVA `0x2c34bc`，Code size `0x108`）**：
   - `IL_0006..0010`: 读取 `CoreEntry.gameContext.battleTeamType`，若为 `0`（`TeamType_Red`）进入上半分支？**注意字节码精确分支**：
     - `IL_000b: ldfld battleTeamType; IL_0010: brtrue IL_005f` —— 当 `battleTeamType == 0`（`TeamType_Red`）时**不跳转**？慢！仔细核对 `IL_001f..0054` 与 `IL_0069..00ae`！
     - **重大细节实证**：请看 `PVCMobaBattle::InitBattleCamera` 原始反编译字节码（RVA `0x2c34bc`）：
       - `IL_000b: ldfld GameContext::battleTeamType`
       - `IL_0010: brtrue IL_005f` → 当 `battleTeamType == 0`（**`TeamType_Red == 0`**）时，不跳转，落入 `IL_0015..0054`，加载的是 **`"Battle_Camera_Blue_5v5_Bigmap"` / `"Battle_Camera_Blue"`**？！
       - 而当 `battleTeamType != 0` 跳到 `IL_005f` 后：`IL_0064: ldfld battleTeamType; IL_0069: ldc.i4.1; IL_006a: bne.un IL_00b4` → 当 `battleTeamType == 1`（**`TeamType_Blue == 1`**）时，落入 `IL_006f..00ae`，加载的是 **`"Battle_Camera_Red_5v5_Bigmap"` / `"Battle_Camera_Red"`**！！
   - **为什么官方在 `battleTeamType == 1 (TeamType_Blue)` 时加载 `Battle_Camera_Red*`，在 `battleTeamType == 0 (TeamType_Red)` 时加载 `Battle_Camera_Blue*`？**
     - 对照原版官服协议 `NetSyncMessage::BattleSVRStartLoadMapResponse`（Line `558426`）与离线默认全部 6 个入口（`LocalBattleTest::OnBattlePreCreated` 等全部写死 `ldc.i4.1; stfld battleTeamType`）：
     - 在《全民超神》引擎命名中，左下角出生阵营恒为 **`TeamType_Blue (1)`**，其默认左下→右上视角相机 Prefab 被美术命名为 **`Battle_Camera_Red*`**（意为“看向红方基地的相机”）；右上角出生阵营恒为 **`TeamType_Red (0)`**，其右上→左下 **180° 翻转相机 Prefab** 被美术命名为 **`Battle_Camera_Blue*`**（意为“看向蓝方基地的相机”）！
     - 同时 `IL_00b4..00dd`：在 5v5 非大乱斗且 `CoreEntry.m_isInHDScene == true` 时自动追加 `"_HD"` 后缀（即红方 5v5 大图加载 `moba/Prefabs/camera/Battle_Camera_Blue_5v5_Bigmap_HD`）。
3. **全部 6 处 `ldc.i4.1; stfld GameContext::battleTeamType` 入口字节码核实**：
   - 全 DLL 搜索 `stfld MAMI.GameContext::battleTeamType` 共 12 处：其中联网死代码 3 处（`BattleSVRStartLoadMapResponse`、`BattleSVRTeamResponse`、`PreLoaderSceneUtils`）、构造函数 `ldc.i4.m1` 1 处、回放观察者 2 处（`ReplayArenaBattleCreator`、`ReplayObActorMgr`）、离线冒险 `LoadingArtwork::StartOfflineAdventure` 1 处，以及实战进入 `MobaEntry` 必经的 **6 处 `ldc.i4.1` 硬编码点**：
     1. `Moba.ArenaBattleCreator::BeginCreateBattle` (`IL_0011..0012`)
     2. `ArenaBattleEnter::OnBattlePreCreated` (`IL_0005..0006`)
     3. `LocalBattleTest::OnBattlePreCreated` (`IL_0005..0006`) —— **联机 `PVCMobaBattle` 主路径**
     4. `GuideBattleEnter::OnBattlePreCreated` (`IL_0005..0006`)
     5. `ObBattleEnter::OnBattlePreCreated` (`IL_0005..0006`)
     6. `ReplayBattleEnter::OnBattlePreCreated` (`IL_0005..0006`)
   - `WemobaPatcher.ApplyRedTeamBattleTeamTypeFix`（`645-692`）在全部 6 处的 `ldc.i4.1` 与 `stfld` 之间精准插入 `call LanHooks::ResolveLocalBattleTeamType`，加上 `HandleMatchInit`（`WemobaLanSession.cs:769`）、`IsLocalHeroOverride`（`LanHooks.cs:316`）、`WemobaLanLockstepDriver.Start`（`141, 145`）四重锁定，确保红方玩家全程 `battleTeamType == TeamType_Red (0)`、`ControlTeamType == TeamType_Red (0)`。
4. **血条、防御塔、小地图颜色与翻转完整链路实证**：
   - **英雄/小兵/防御塔敌友血条**：`HUDRoot::initTopheadComponent`（`IL_0018..002e`）调用 `GameUIUtil::isMyTeamType(actor.Team.m_TeamType)`（比较 `actor.Team.m_TeamType == CoreEntry.gameContext.battleTeamType`）。红方玩家（`battleTeamType == 0`）看红方英雄/红方小兵/红方防御塔返回 `true` → `BloodColor = 0`（友方色），看蓝方英雄/蓝方小兵/蓝方防御塔返回 `false` → `BloodColor = 1`（敌方红色）！
   - **本机绿血条 vs 友军英雄蓝血条**：`UnitHeadInfo::ApplyBloodColor`（`IL_004e..0091`）+ `WemobaLanLockstepDriver.Start`（`152-163`）显式对本阵营全体成员调用 `ally.actorInfo.headInfo.ChangePVCBloodDisp(ally == myControlledActor)`，本机英雄设为绿色（`"xuetiao"` / `"s_e_hp3_1"`），同队红方友军设为蓝色（`"lanse"` / `"s_e_hp6_1"`）。
   - **小地图翻转与队友顶栏头像条**：`MobaMiniMap::InitMapObj`（`IL_0222` 读 `BattleUitls::GetOwnerActorTeamType()` 翻转坐标与建筑/小兵红蓝图标，`IL_0381..0390` 比较 `m_TeamType == battleTeamType`）、`MobaMiniMap::PlayerPostInit`（`IL_005e..006d` 绑定同队 4 名红方队友至左上角 `allyHeroItems`），且 `WemobaLanLockstepDriver.cs:465` 小地图信号同步已在红方乘 `mapSign = -1.0f`。

---

## 三、联机房间 ↔ `GodxRankedLocal` / `GodxBotRoster` 隔离核查（关键发现！）

### 3.1 为什么“冷启动后直接打异地联机”不会覆盖 2~10 号好友的模型皮肤与局内头顶名？

1. **`PVPHeroSelectCtrl::CheckStart` 已被 `OnHeroSelectConfirm` 100% 短路拦截**：
   - 在 `v55-merged` 中，`GodxBotRoster::Begin(MBHeroData[] blue, MBHeroData[] red)` **全 DLL 唯一调用点**位于 `PVPHeroSelectCtrl::CheckStart` 的 `IL_012d`（紧随其后 `IL_0188` 调用 `GodxRankedLocal::StartBattle()`）。
   - 在异地联机选人界面点击「锁定出战 / 强制开局」时，`WemobaPatcher` 在 `CheckStart` 入口 `IL_0000` 注入的 `PrependBoolInterceptVoid(..., LanHooks::OnHeroSelectConfirm)` 返回 `true` 并直接 `ret`（`WemobaLanNativeRoomUI.cs:718-757`），**永远不会执行到 `IL_012d` 的 `GodxBotRoster::Begin` 和 `IL_0188` 的 `GodxRankedLocal::StartBattle`**。
2. **联机开局 `HandleMatchInit` 完全绕过 `CheckStart`**：
   - 服务端下发 `MSG_MATCH_INIT (0x21)` 后，`WemobaLanSession.HandleMatchInit`（`693-786`）自行按 `init.Roster` 构建 1~10 号玩家的 `MBHeroData`（写入每位真实好友的 `dwUsingSkin = (uint)skinId`），直接调用 `ctx.InitLocalTeam(blueHeroes, redHeroes)` 并 `ChangeScene(5, "MobaEntry")`。
   - 因此在冷启动直进联机时，`GodxBotRoster.names == null`、`GodxBotRoster.skins == null`，**2~10 号真实好友的局内 3D 英雄皮肤与头顶昵称 100% 不会被覆盖**。

### 3.2 跨局交叉污染漏洞实证（先打一把离线单机/排位，再进异地联机房间！）

反编译 `GodxBotRoster` 全部 9 个方法与 `GodxRankedLocal` 全部 12 个方法后，实证发现 **2 个 P1 级跨局状态残留 Bug**（当玩家在同一进程内**先玩过任意一把离线 1v1/3v3/5v5 人机或离线排位**，使 `GodxBotRoster::Begin` 执行过一次后，静态数组 `GodxBotRoster.names` / `skins` / `borders` 永久驻留非空；随后再去开房/加房打异地联机时触发）：

#### `[P1-2]` 先单机后联机时，`GodxBotRoster` 旧缓存会覆盖联机 Loading 页 2~10 号好友的皮肤立绘与头像框，并篡改结算战绩表 2~10 号好友昵称！
- **字节码铁证 A（Loading 加载界面皮肤立绘 & 边框被旧人机覆盖）**：
  - `PVCLoadingCtrl::InitPanel`（`IL_01ca, IL_021f, IL_02e7`）在渲染每张加载卡前调用 `GodxBotRoster::SelectCard(pos, isEnemy)`，随后进入 `PVCPlayerItem::UpdateItem`。
  - `PVCPlayerItem::UpdateItem` 在 `IL_0127` 调用 `GodxBotRoster::CardSkin(originalSkin, isMe)`：对于 `myTeam[0]` 以外的所有槽位（`isMe == false`，即蓝方 2~5 号与红方 6~10 号真实好友！），只要上一把单机留下的 `GodxBotRoster.names != null && card > 0 && card < names.Length`，`CardSkin` 就会**返回上一把单机第 `card` 号人机的 `GodxBotRoster.skins[card]`**！
  - 紧接着 `IL_02ff..0330` 用这个**错误的旧人机皮肤 ID** 调用 `HeroSkinMgr::GetSkinMiddleTextureName` 与 `LoadingArtwork::ApplyPvc` 加载半身像立绘，并在 `IL_028c` 调用 `GodxBotRoster::ShowFrame` 刷上随机人机头像框！
  - 虽然 `LanHooks::OnPvcLoadingInit` 在 `InitPanel` 末尾把 `playerNameTxt` 和 `heroNameTxt` 文字改回了好友昵称与真实皮肤名，**但卡片上的半身像立绘 Texture（`heroImge`）和皮肤角标（`ShowSkinLogo`）已经被旧人机皮肤污染了**（甚至因为旧人机皮肤 ID 不属于当前好友选的英雄，导致半身像立绘加载为空或错乱）！
  - 此外，当本机玩家在**红方**（`MySlot >= teamSize`）时，`PVCLoadingCtrl::InitPanel` 传给 `myTeam[0]`（蓝方 1 号位玩家！）的 `isMe` 是 `true`（`IL_017e..01d4` 硬编码 `index == 0` 为 `isMe=true`），导致蓝方 1 号位显示本机 VIP/头像框，而真正的红方本机卡片在 `enemyTeam` 里 `isMe=false`。
- **字节码铁证 B（联机局后结算战绩表 2~10 号真实好友昵称被覆盖成单机人机假名！）**：
  - 联机对局属于 `PVCMobaBattle`（`BattleUitls.CurrentBattle is PVCMobaBattle == true`）。
  - 水晶爆炸结算时，`BattlePvcMobaResultEvaluator::SetPVCBattleStatistic` 在 `IL_0704` 无条件调用 `GodxBotRoster::Result(PvpBattleStatistic)`；同时结算面板 `ResultData::GetPlayerData`（`IL_06ff` -> `GodxBotRoster::StatResult`）与 `ResultData::GetPlayerDataByActor`（`IL_067d, IL_0685` -> `GodxBotRoster::ActorResult` -> `GodxBotRoster::ActorSlot`）无条件检查 `GodxBotRoster.names != null`。
  - 一旦上一把单机留下了非空的 `GodxBotRoster.names`（且未在进联机时清空），**联机打完弹出的胜利/失败结算战绩面板上，2~10 号真实好友的昵称会被全部强行篡改成上一把单机人机的随机名字**！
  - （注：局内头顶昵称 `UnitHeadInfo::UpdateName` 在 `IL_033b` 虽也会调用 `GodxBotRoster::HeadName` 覆盖 2~10 号头顶名，但因 `WemobaPatcher` 用 `InsertBeforeEveryRet` 把 `LanHooks::OnUnitHeadUpdateName` 插在了 `IL_0340 ret` 之前、即 `IL_033b` 之后，恰好把头顶名救了回来；但结算页与 Loading 立绘没有被救回！）

#### `[P1-3]` 从离线排位赛选人界面点返回再进联机时，`GodxRankedLocal.ranked` 残留 `true` 会劫持退出房间路由并误加减排位积分！
- **字节码铁证**：
  - 当玩家点击离线排位赛 `QualifyingSystemCtrl::SingleMobaFuc` 时，`GodxRankedLocal::Open(bool)` 将静态标志 `GodxRankedLocal.ranked = true`（`IL_0013`）。
  - `GodxRankedLocal::Cancel()`（被 `BattleServerLogicCtrl::QuitDefaultRoom` 调用）**只重置了 `Default=false, gameType=0`，并没有把 `GodxRankedLocal.ranked` 设为 `false`**（对比 `Cancel()` RVA `0x36f468` 与 `Clear()` RVA `0x36f4c7`，只有 `Clear()` 才会执行 `ranked = false`）！
  - 若玩家打开排位选人后点左上角返回退出到对战大厅，再去创建/加入异地联机房间：
    1. 联机打完结算调用 `ResultData::RefreshResult` -> `GodxRankedLocal::Finish(won)`（`IL_000c` 读 `ranked == true`），**联机开黑输赢会误增减玩家的本地离线排位赛胜点/连胜纪录**；
    2. 玩家退出联机房间调用 `ExitRoomToOriginLobby()` -> `UIEntryMgr.Instance.Entry(PVP_BATTLE_ENTRY=6, ...)`，而 `UIEntryMgr::Entry` 入口 `IL_0001` 钩了 `GodxRankedLocal::Destination(requested)`：当 `ranked == true && requested == 6` 时被强行改写成 `0x52 (82, QUALIFYING_ENTRY)`，跳错界面！

#### `[P1-2]` & `[P1-3]` 精确最小修复代码（仅需在联机建房/加房/开局时一键清空 `GodxBotRoster` 与 `GodxRankedLocal` 静态残留，零侵入离线模式！）

`WemobaPatcher.cs` 在 `PromoteVisibility` 的 `fullTypePromotions` 数组中加入 `"GodxBotRoster"` 和 `"GodxRankedLocal"`（两者均为 `static` 类，无实例字段序列化风险），然后在 `WemobaLanSession.cs` 新增一个清理辅助函数并在 `OnEnteredRoom` 与 `HandleMatchInit` 入口调用即可彻底根治：

```csharp
// WemobaLanSession.cs: 新增 ClearOfflineGodxStateForOnline()，在进入联机房间 & HandleMatchInit 开头调用
public static void ClearOfflineGodxStateForOnline()
{
    try
    {
        // 1. 彻底清空上一把单机残留的 GodxBotRoster 静态数组，使 HasCard()==false、ActorSlot()==-1
        //    100% 杜绝污染联机 Loading 立绘/头像框、局内头顶名与局后结算面板好友真名！
        GodxBotRoster.names = null;
        GodxBotRoster.skins = null;
        GodxBotRoster.borders = null;
        GodxBotRoster.players = null;
        GodxBotRoster.heroes = null;
        GodxBotRoster.logged = null;
        GodxBotRoster.card = 0;
        GodxBotRoster.LocalGemHero = 0;

        // 2. 彻底复位离线排位状态机，防止排位选人返回后污染联机结算积分与退房跳转路由
        GodxRankedLocal.Clear();
    }
    catch
    {
    }
}
```

此外，针对联机 Loading 界面 2~10 号真实好友的**皮肤半身像立绘**（在清空 `GodxBotRoster` 后，原版 `PVCPlayerItem::UpdateItem` 对 `isMe == false` 默认回退显示该英雄默认原皮立绘 `stDefaultSkin`），可在 `LanHooks.ApplyOnlineLoadingSide`（`LanHooks.cs:380-416`）顺手补上 6 行调用 `LoadingArtwork.ApplyPvc`，让 2~10 号好友在加载页也 100% 展示各自选中的皮肤立绘与角标：
```csharp
// LanHooks.cs: ApplyOnlineLoadingSide 内当 rs.ResolvedSkinId > 0 时同步刷新好友皮肤立绘与角标
string midTex = HeroSkinMgr.GetSkinMiddleTextureName(rs.ResolvedHeroId, rs.ResolvedSkinId.ToString());
card.ShowSkinLogo(rs.ResolvedSkinId);
LoadingArtwork.ApplyPvc(card, rs.ResolvedHeroId, rs.ResolvedSkinId, midTex, card.OnLoadFinish);
```
（注：需在 `WemobaPatcher.PromoteVisibility` 中同步加入 `"LoadingArtwork"`）。

---

## 四、隐私安全与零悬浮窗复查

对 `wemoba-lan/client-patch/` 全部源码与构建脚本逐行扫描核验结果如下：

1. **开房口令 `chuxia0621`**：
   - 全仓代码与脚本搜索 `chuxia0621`：**`0` 命中**（且 `build.sh:235` Gate 3 设有硬拦截）。
   - 客户端口令由首次建房触发 `INVALID_CREATE_SECRET` 时弹出原生 `PVPRoomTipsCtrl` 输入框由房主自行输入并保存在本地 `PlayerPrefs["wemoba_lan_create_secret"]`（`WemobaLanSession.cs:146, 179, 608-615`），好友加入房间仅输 6 位数字房号无需口令。
2. **服务器域名 `moba.920xingke.com` 与 IP `42.194.211.103` 零 UI/报错暴露**：
   - **UI 面板与 Toast**：
     - `WemobaLanNativeRoomUI.cs` 所有 Toast 提示均为纯中文中性文案（`"正在连接服务器创建 5V5 房间..."`、`"已切换联机服务器"`、`"与联机服务器断开连接，请检查网络"`、`"连接联机服务器失败，请检查网络后重试"`），房间顶栏仅展示 `"房间号: 123456  (5v5开黑 · 28ms)"`（`FormatRoomHeaderText`，`WemobaLanNativeRoomUI.cs:587-596`），**零域名、零 IP、零端口显示**。
   - **网络异常与服务端 Error 包双重脱敏**：
     - 底层 Socket 异常：`WemobaLanSocket.SanitizeError`（`WemobaLanSocket.cs:257-264`）将 `"42.194.211.103"`、`"moba.920xingke.com"`、当前 `WemobaLanSession.ServerHost` 及 `CreateRoomSecret` 全部替换为 `"***"`，且连接失败 Toast 并不直接打印底层异常原文，只弹固定提示 `"连接联机服务器失败，请检查网络后重试"`（`WemobaLanSession.cs:568`）。
     - 服务端 `MsgType.ERROR (0x0F)`：`WemobaLanSession.cs:628-632` 将 `msg` 中的 `LEGACY_SERVER_IP`、`DEFAULT_SERVER_HOST`、`ServerHost` 全部剔除并将 `CreateRoomSecret` 替换为 `"***"` 后才传给 `ShowToast`。
3. **全仓零 `OnGUI(` 悬浮窗核查**：
   - `wemoba-lan/client-patch/runtime/*.cs`（共 9 个 C# 文件）：**`0` 处 `OnGUI(`**、**`0` 处 `GUI.` / `GUILayout.`**。
   - `WemobaLanRoomOverlay.cs` 为纯后台无头 `MonoBehaviour`（仅执行 `Update()` 网络轮询与 `OnApplicationPause()` 切后台补帧）。
   - `WemobaHomeBgSwitcher.cs` 为纯静态冷启动轮播器（仅读写 `PlayerPrefs["wemoba_home_bg_idx"]` 返回 10 张官方 `UI_BG_*` 资源名，无任何自绘按钮或悬浮条）。
   - （注：历史归档实验目录 `wemoba-lan/hd-map/home_bg_switcher/WemobaHomeBgSwitcher.cs:939` 中仍存留一份旧版未参与构建的 `OnGUI()` 备份文件；`client-patch/build.sh:121` 仅编译 `client-patch/runtime/*.cs` 且在 `build.sh:230` 强制执行 `OnGUI(` 门禁检查，产物 APK 100% 零 `OnGUI`。若需仓库级洁癖，可后续清理归档目录 `hd-map/home_bg_switcher/`，记为 **P2-2**。）

---

## 五、分级问题汇总清单（P0 / P1 / P2）

### P0（阻断级）
- **无（0 项）**。核心异地联机建房/加房、红方 180° 视角/血条/小地图、常规英雄 3D 选人换肤、冷启动联机好友阵容隔离、隐私防泄露与零悬浮窗全部通过字节码核验。

### P1（高优先级建议修复 —— 特定英雄/跨局操作边界 Bug）
1. **`[P1-1]` 英雄 `#38`（齐天大圣）被 `GodxLocalSkin::UseId` 硬编码返回 `65500` 劫持 + 联机选 `65500` 被 `IsValidSkinForHero` 过滤**
   - **定位**：`v55-merged` `GodxLocalSkin::UseId`（RVA `0x3749f0`）+ `wemoba-lan/client-patch/runtime/WemobaLanDetRandom.cs:204-226`。
   - **影响**：英雄 `#38` 点「使用」切回原版皮肤时卡片仍显示 `65500` 为「使用中」；联机选 `#38` 的 `65500` 皮肤进局会脱皮变成其他皮肤。
   - **修复**：按上文 §1.2 最小补丁，令 `GodxLocalSkin::UseId` 仅在 `original <= 0` 时兜底 `65500`，并在 `IsValidSkinForHero` 放行 `(38, 65500)`。
2. **`[P1-2]` 先打离线单机再打联机时，`GodxBotRoster` 静态数组残留污染联机 Loading 立绘/边框与局后结算页 2~10 号真实好友昵称**
   - **定位**：`v55-merged` `GodxBotRoster::{CardSkin,ShowFrame,Result,StatResult,ActorResult}` + `WemobaLanSession.cs`（`OnEnteredRoom` / `HandleMatchInit` 未清空 `GodxBotRoster` 静态字段）。
   - **影响**：冷启直进联机不受影响；但若先打过一把单机人机，后续联机的 Loading 半身像与局后结算表 2~10 号好友名字会被覆盖成上一把单机人机数据。
   - **修复**：按上文 §3.2 最小补丁，在进入联机房间及 `HandleMatchInit` 时将 `GodxBotRoster.names/skins/borders/players/heroes/logged` 置 `null`（并可选在 `ApplyOnlineLoadingSide` 调 `LoadingArtwork.ApplyPvc` 展示好友真实皮肤半身像）。
3. **`[P1-3]` 打开离线排位选人后点返回再进联机，`GodxRankedLocal.ranked` 残留 `true` 导致联机结算误算排位分及退房跳错页面**
   - **定位**：`v55-merged` `GodxRankedLocal::{Cancel,Destination,Finish}`。
   - **修复**：按上文 §3.2 最小补丁，在进入联机房间及 `HandleMatchInit` 时调用 `GodxRankedLocal.Clear()`。

### P2（低优先级体验/仓库整洁优化）
1. **`[P2-1]` 联机结算战绩面板在清空 `GodxBotRoster` 后，远端好友在 `BattlePvcMobaResultEvaluator::SetPVCBattleStatistic` 默认读取 `BattleServerLogicCtrl.defaultPlayers` 名字**
   - **定位**：`BattlePvcMobaResultEvaluator::SetPVCBattleStatistic`（`IL_067d..06ba`）及 `ResultData::GetPlayerDataByActor`。
   - **建议**：清空 `GodxBotRoster` 后，可在 `HandleMatchInit` 同步用 `init.Roster` 填充 `BattleServerLogicCtrl.defaultPlayers`（或 hook `ResultData::GetPlayerDataByActor`），使联机局后结算面板 100% 显示全部 1~10 号真实好友昵称。
2. **`[P2-2]` 旧归档目录 `wemoba-lan/hd-map/home_bg_switcher/` 仍保留历史 `OnGUI()` 实验代码**
   - **定位**：`wemoba-lan/hd-map/home_bg_switcher/WemobaHomeBgSwitcher.cs:939`（不参与 `client-patch/build.sh` 编译）。
   - **建议**：后续整理仓库时移除或归档标注，使全仓任意子目录 `grep OnGUI(` 均为 0。
