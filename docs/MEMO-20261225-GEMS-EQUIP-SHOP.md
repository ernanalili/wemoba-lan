# 宝石隔离与联机同步 · 装备预设 · 战斗预购 · 合成路径 — 实现备忘录（2026-12-25）

> **交接说明**：本备忘录对应用户新增的 4 项功能/改造需求，已全部完成源码级实证与架构设计；因另一对话正在修改 `client-patch/runtime/LanHooks.cs` 与 `client-patch/build.sh`，**本会话未改任何业务代码**，供合入对话按本清单统一落地。
>
> **严守红线**：
> 1. 所有注入 `Assembly-CSharp.dll` 的 hook 必须 `public static`、**零泛型 `MethodSpec`**（Mono 2.0 Gate 1c）。
> 2. 若在 `WemobaPatcher.cs` 中新提权（`private/protected -> public`）`MonoBehaviour`/`ScriptableObject` 的非 `[SerializeField]` 字段，**必须**同步设置 `fd.IsNotSerialized = true` 并通过 `--verify-notserialized`。
> 3. **帧同步红线**：
>    - 宝石同步必须通过服务端 `MATCH_INIT.roster[].stone_ids` 权威下发，所有端读取完全一致的数据，**严禁**在局内战斗读本机 `PlayerPrefs`。
>    - 装备预设、战斗内预购、合成路径展示**仅作用于本地玩家的商店 UI / 快捷购买推荐队列**（不碰 `AIPVPArm`、不改任何锁步指令协议），点击购买仍走现有 `SendQuickBuyArm` / `BattleSVRTradeArmRequest`（ExtCmd 16/17），100% 零 Desync 风险。

---

## 总览表：4 项需求与交付层级

| 模块 | 需求目标 | 交付层级 | 涉及文件 | 服务端改动 |
|---|---|---|---|---|
| **M1** | **9 级宝石绝不暴露给玩家 UI，仅在后台默认给人机** | **基包 + 热更** | `WemobaPatcher.cs`、`LanHooks.cs` | 无 |
| **M2** | **联机同步玩家自定义 5 级宝石页（`stone_ids`）** | **基包 + 热更** | `LanProtocol.cs`、`WemobaLanSession.cs`、`WemobaLanNativeRoomUI.cs`、`LanHooks.cs`、`WemobaPatcher.cs` | **无**（`room_manager.ts` & `protocol.ts` 已完整实现 `stone_ids`！） |
| **M3** | **装备预设（`DefineEquip`）联机选人直达入口与全模式生效校验** | **热更（+可选基包兜底）** | `WemobaLanNativeRoomUI.cs`、`LanHooks.cs` | 无 |
| **M4** | **战斗内装备预购（Pre-Order）+ 装备合成路径完整显示（连线 Bug 修复 + 配方树文本）** | **基包 + 热更** | `WemobaPatcher.cs`、`LanHooks.cs` | 无 |

---

## M1：9 级宝石彻底隐藏，仅后台默认给人机

### 1.1 实证背景
- 官方底包 `assets/Res/Tdr.bytes` 中：`BaseConfig(10) = 5`（全局上限 5 级），`PreciousStoneDesc` 全部 90 条记录的 `bMaxLevel = 5`。
- 对 10 种宝石中全部 9 个进入 PVP 折算（`AttrPVE2PVPDesc` / `AttrLvlUpPVE2PVPDesc`）的属性，**5 级已经触及官方硬上限 `iMax`**（例如红宝石 5 级与 9 级在 PVP 均折算为 `+120 HP, +26/lv`）。
- 目前 9 级宝石唯一“暴露”给玩家的漏洞在 **`LoadingArtwork::EnsureGemPages()` (`LoadingArtwork.cs:225-250`)**：首次初始化本地 6 页时直接 `int.Parse(GemDefaults[b-1])` 塞了 `2019..2109`（9 级），如果玩家没保存过该页，`ReadGemPage` 早退跳过 `ReadLegacySlots`，导致玩家打开宝石界面看到 9 级宝石！

### 1.2 实现方案
1. **彻底封死玩家 UI 暴露 9 级（基包 `WemobaPatcher.cs` + `LanHooks.cs`）**：
   - 在 `LoadingArtwork::EnsureGemPages()` 末尾（每个 `ret` 前）插入调用 `LanHooks.ClampPlayerGemPagesToMaxLv5()`：
     ```csharp
     public static void ClampPlayerGemPagesToMaxLv5()
     {
         try
         {
             StoneSchemeList list = PVPStoneCache.stStoneSchemeList;
             if (list == null || list.astStoneSchemeListList == null) return;
             for (int i = 0; i < list.bStoneSchemeListNum && i < list.astStoneSchemeListList.Length; i++)
             {
                 StoneScheme s = list.astStoneSchemeListList[i];
                 if (s == null || s.StoneSlotList == null) continue;
                 VersusStoneLevels40.ReadLegacySlots(s.StoneSlotList);
             }
         }
         catch { }
     }
     ```
   - 效果：玩家打开大厅宝石页、选人宝石下拉框、单机/联机个人页，**永远只存在 1~5 级宝石**，彻底杜绝 9 级宝石出现在任何 UI 或玩家存档里。
2. **后台人机默认保留 9 级（热更 `LanHooks.cs:6752-6838`）**：
   - `FindVersusStone(uint id)`：当 `id` 属于后台人机预设路径时放行 `1..9` 级（玩家个人页/联机自定义 `stone_ids` 严格只认 `1..5` 级并钳制到 `5`）。
   - `ReadVersusStoneScheme`：当走后台人机预设（单机 `page == 255` 或联机 AI 槽位 `isAi == true`）时，直接读取 `LoadingArtwork.GemDefaults` 中的原始 9 级预设 ID（`20X9 / 2109`）给人机，不向任何 UI 暴露。

---

## M2：联机自定义 5 级宝石页同步（复用服务端现成 `stone_ids`）

### 2.1 服务端核验（无需改动）
`server/src/protocol.ts:107-132` 与 `server/src/room_manager.ts`（`L1201, 1485, 1889, 2248, 2379, 3898`）**已 100% 实现** `stone_ids: number[6]`：
- `CREATE_ROOM_REQ`、`JOIN_ROOM_REQ`、`SELECT_HERO_REQ` 均接收并校验 `stone_ids`；
- `ROOM_STATE` 与 `MATCH_INIT.roster[]` 均已原样广播 `stone_ids`（AI 槽位默认 `[0,0,0,0,0,0]`）。

### 2.2 客户端端到端改造

#### Step 1：`LanProtocol.cs` 解析 `stone_ids`
- 在 `RoomPlayerView` 和 `MatchRosterSlot` 各新增字段：`public int[] StoneIds = new int[6];`
- 新增静态解析助手 `GetIntArrayFixed6(JsonData obj, string key)`（纯 `for` 循环，零 LINQ/泛型）：
  - 在 `ParseRoomSnapshot` (`L587` 附近) 解析 `pv.StoneIds = GetIntArrayFixed6(p, "stone_ids");`
  - 在 `ParseMatchInit` (`L654` 附近) 解析 `s.StoneIds = GetIntArrayFixed6(r, "stone_ids");`

#### Step 2：`WemobaLanSession.cs` 收集、上报、存储 10 槽 `stone_ids`
1. **本地当前宝石页读取与钳制（保证 100% 合法 1~5 级）**：
   ```csharp
   public static int[] GetLocalClampedStoneIds()
   {
       int[] outIds = new int[6];
       try
       {
           LoadingArtwork.EnsureGemPages();
           LanHooks.ClampPlayerGemPagesToMaxLv5();
           byte curPage = PVPStoneCache.GetCurUseScheme();
           StoneScheme scheme = PVPStoneCache.GetStoneScheme(curPage);
           if (scheme != null && scheme.StoneSlotList != null)
           {
               int n = Math.Min(6, scheme.StoneSlotList.Length);
               for (int i = 0; i < n; i++)
               {
                   outIds[i] = ClampSinglePlayerStoneIdToLv5(scheme.StoneSlotList[i]);
               }
           }
       }
       catch { }
       return outIds;
   }

   public static int ClampSinglePlayerStoneIdToLv5(int rawId)
   {
       if (rawId < 2011 || rawId > 2109) return 0;
       int rem = rawId % 10;
       if (rem == 0) return 0;
       if (rem > 5) return (rawId / 10) * 10 + 5;
       return rawId;
   }
   ```
   配套辅助 `BuildJsonIntArray(int[] arr)` 返回 `JsonData` 数组（`arr.SetJsonType(JsonType.Array)` 后逐项 `Add(arr[i])`）。
2. **三处发包带上 `req["stone_ids"]`**：
   - `SendCreateRoomNow` (`WemobaLanSession.cs:636`)：`req["stone_ids"] = BuildJsonIntArray(GetLocalClampedStoneIds());`
   - `SendJoinRoomNow` (`WemobaLanSession.cs:702`)：`req["stone_ids"] = BuildJsonIntArray(GetLocalClampedStoneIds());`
   - `RequestSelectHero` (`WemobaLanSession.cs:841`)：`req["stone_ids"] = BuildJsonIntArray(GetLocalClampedStoneIds());`
   - 新增 `NotifyLocalStoneSchemeChanged()`：当玩家在联机选人界面切了宝石页，立刻调用 `RequestSelectHero(SelectedHeroId, SelectedSkinId, IsLocalPlayerReadyInSnapshot(), RoomHeroSelectSignal)` 同步最新 `stone_ids` 到房间！
3. **`HandleMatchInit` 保存全局对称槽位宝石表（按 `slotIndex 0..totalSlots-1`）**：
   - 新增静态数组：`public static int[][] OnlineSlotStoneIds;`、`public static bool[] OnlineSlotIsAi;`
   - 在 `HandleMatchInit` (`WemobaLanSession.cs:2585-2615`) 遍历 `blueRoster` / `redRoster` 时，按 `slotEntry.Slot` 写入：
     - `OnlineSlotIsAi[slot] = slotEntry.IsAi;`
     - `OnlineSlotStoneIds[slot] = CloneAndClampStoneIds(slotEntry.StoneIds);`（若是真人，全部钳制在 `1..5` 级；若是 AI，置 `null` 走后台 9 级预设）。
   - 提供确定性查找方法 `TryResolveOnlineActorSlot(ActorInfo info, out int slotIndex)`：
     - 利用 `info.battleActor.Team.m_TeamType`（Blue/Red）与 `info.battleActor.Team.QueryHeroIndex(info.battleActor.ActorId)` 索引 `OnlineBlueSlots[idx]` / `OnlineRedSlots[idx]`，**无需依赖 `OwnerPlayerObjID`，在蓝红双端 100% 确定性映射到同一个 `slotIndex`！**

#### Step 3：选人界面切宝石页修复（`SchemeSelectItemCtrl` & `PVPsmSelectPanelCtrl`）
- **关键坑点已查明**：[SchemeSelectItemCtrl.cs](file:///Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs/Assembly-CSharp/SchemeSelectItemCtrl.cs#L66-L79) 和 [PVPsmSelectPanelCtrl.cs](file:///Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs/Assembly-CSharp/PVPsmSelectPanelCtrl.cs#L220-L232) 在 `MobaGameType.gameType != SINGLE && !BattleServerLogicCtrl.Default` 时会调死的 `NetSyncMessage.Inst.SendUseStoneScheme(...)`！
- **修复**：
  - 基包在 `NetSyncMessage::SendUseStoneScheme(int schemeId)` 头部注入 `LanHooks.InterceptSendUseStoneScheme(int schemeId)`：联机/本地模式下直接转调 `LocalPreferences41.SaveSelectedHeroPage((byte)schemeId); PVPStoneCache.SendUseRoleStoneChcemeReq(schemeId);` 并返回 `true` 拦截死网包。
  - 基包在 `PVPStoneCache::SendUseRoleStoneChcemeReq(int iSchemeid)` 尾部（或 `InterceptSendUseStoneScheme` 内）回调 `WemobaLanSession.NotifyLocalStoneSchemeChanged()`。
  - 在 `WemobaLanNativeRoomUI::OnHeroSelectShown` (`L2840+`) 确保 `ctrl.stoneCtrl.gameObject.SetActive(true)`，选不同英雄时触发 `ctrl.stoneCtrl.ChangeHeroUseShceme(heroId)`，确认选人时调 `ctrl.stoneCtrl.SaveHeroUseShceme(heroId)`，体验与官方完全一致！

#### Step 4：局内按槽位读取自定义 5 级宝石（`WemobaPatcher.cs` + `LanHooks.cs`）
- **升级 Hook `H-09` (`WemobaPatcher.cs:1632-1643` `VersusStones39::SelectPage`)**：
  - 原来写死 `if (LanHooks.IsOnlineMatch()) return 255;`。
  - 改为在 `SelectPage(byte playerPage, ActorInfo info)` 入口：
    ```csharp
    if (LanHooks.IsOnlineMatch()) return LanHooks.SelectOnlineStonePage(playerPage, info);
    ```
  - `LanHooks.SelectOnlineStonePage(byte playerPage, ActorInfo info)` 实现：
    - 若 `WemobaLanSession.TryResolveOnlineActorSlot(info, out int slot)` 成功，返回 `(byte)(200 + slot)`（范围 `200..209`）；否则返回 `255`。
- **升级 `LanHooks.ReadVersusStoneScheme(byte page, int heroId, string[] presets)` (`LanHooks.cs:6789-6838`)**：
  - 当 `WemobaLanSession.IsOnlineGame && page >= 200 && page < 210`：
    - `int slot = page - 200;`
    - 若 `!WemobaLanSession.IsOnlineSlotAi(slot)` 且该槽位 `stoneIds` 至少有 1 颗有效 1~5 级宝石：直接用这 6 颗 `stoneIds` 构造 `StoneScheme` 返回！（**真人使用自己的 5 级自定义宝石页，全端 100% 同源确定性！**）
    - 若该槽位是 AI 人机：走后台人机 9 级默认预设（不钳 5 级，不暴露给 UI）。
    - 若该槽位是真人但 `stoneIds` 全为 0（如旧客户端/未编辑空页）：回退到按 `heroId` 职业匹配的 **5 级公平预设**。

---

## M3：装备预设（自定义出装 `DefineEquip`）

### 3.1 现状核验
- **核心功能底包已有**：[DefineEquipMgr.cs](file:///Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs/Assembly-CSharp/DefineEquipMgr.cs#L103-L147) 已将自定义出装保存到 `PlayerPrefs`（`offline.loadout.v2.0..5.<heroId>`、`offline.loadout.v2.mode.<heroId>`），并在构造/`Init` 时恢复英雄 `1..102` 的全部本地预设。
- **战斗内已自动对接**：`MobaGameHeroInfo::PlayerPostInit` (`L810`) 初始化 `ArmRecommendRule(..., useCustomRecommend: true)`，且 `GameShopingPanelCtrl::GetRecommendDescList()` (`L752`) 调用 `ArmDataBase.GetRecommendPageDescList(CoreEntry.gameContext.OwnerPlayerID, curMainlandID)`，最终都走 `ArmDataBase.GetCustomRecommendDescList` 读取 `DefineEquipMgr.HeroDefienEquipDic[heroId]`！
- **需要补齐的 3 处缺口**：
  1. **入口太深 / 联机选人界面无入口**：目前只有 `大厅 -> 英雄 -> 英雄详情 -> 自定义出装` 一个深层入口，玩家在联机房间/选人界面切英雄后无法顺手配出装。
  2. **`OwnerPlayerID` 联机对齐核验**：在 `WemobaLanSession::HandleMatchInit`（`L2615` 附近）显式同步 `ctx.OwnerPlayerID = myHeroId;`（避免切过模式后 `OwnerPlayerID` 残留旧英雄 ID，导致商店「推荐」页读错英雄的装备预设！）。
  3. **`1913` 火力全开 / `1914` 克隆 / `1901` 等地图 `CurMainlandID` 映射**：确认 `ArmDataBase.GetCustomRecommendDescList` 中若当前 `mainlandId` 在 `PVPShopDesc` 无专属条目，能稳定回退 `defaultMainlandId = 1`（`PVPShopDesc` 仅含 `mapID = 1 / 1902 / 1908`，且三者 `wCustomArmID == wArmID` 完全一致）。

### 3.2 实现方案（热更为主：`WemobaLanNativeRoomUI.cs` + `WemobaLanSession.cs` + `LanHooks.cs`）
1. **在联机选人界面 (`PVPHeroSelectCtrl`) 挂「出装预设」直达按钮**：
   - 在 `WemobaLanNativeRoomUI::OnHeroSelectShown` / `RefreshHeroSelectStage` 中，在选人界面底部（紧邻召唤师技能/宝石页控件旁）创建一个轻量 NGUI 按钮「出装预设」（克隆现有原生小按钮样式，不改预制体）。
   - 点击时：
     - 读取当前选中 `heroId = ctrl.heroModel.heroId`（若为 0 则用 `SelectedHeroId` 或 `41`）。
     - **先确保 `HeroCache.HeroInfo.wHeroNum > 0`**（防止冷启动未打开过英雄列表时 `PlayerDefineEquipPanelCtrl.OnShow` 报错），并以悬浮/子面板方式打开 `UIEntryMgr.Instance.Entry(UIEntryFun.PVPPlayerDefineEquip, heroId)`（或者用轻量内嵌弹窗/返回时自动回 `UI_PVPHeroSelect`，确保不退出当前联机房间且 `PickingHeroViaNativeUI` 与心跳不断！）。
     - **重要保护**：从选人界面打开 `PVPPlayerDefineEquipPanel` 期间，设置 `_editingDefineEquipInHeroSelect = true`，拦截其返回按钮回调使其只关 `PVPPlayerDefineEquipPanel` 并恢复显示 `UI_PVPHeroSelect`，绝不触发 `LeaveRoom`！
2. **修复 `HandleMatchInit` 的 `OwnerPlayerID` 与 `DefineEquipMgr` 兜底**：
   - 在 `WemobaLanSession::HandleMatchInit` 写入 `ctx.OwnerPlayerID = localResolvedHeroId;`。
   - 在 `GameShopingPanelCtrl::GetRecommendDescList`（或 `OnShow`）确认 `CoreEntry.gameContext.OwnerPlayerID` 与 `BattleUitls.GetOwnerControlledActor().roleID` 一致，不一致时即时纠偏，保证联机「推荐」页 100% 展示当前出战英雄的自定义出装预设。

---

## M4：战斗内装备预购 + 装备合成路径完整显示

### 4.1 装备合成路径（修原版连线 Bug + 右侧详情配方树）

#### 根因实证
1. **原版连线代码重入清空 Bug（[GameShopingPanelCtrl.cs:1043-1096](file:///Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs/Assembly-CSharp/Moba/GameShopingPanelCtrl.cs#L1043-L1096)）**：
   - `DrawComItemLinks(item)` 用共享成员 `this.armItemList` 收集 1 级装备可合成的 2 级装备列表并 `for (int j = 0; j < armItemList.Count; j++)` 遍历；
   - 循环体内调 `DrawCompItemLinks(armItemList[j], subLevel: true)`，而 `DrawCompItemLinks` **一开头就执行 `armItemList.Clear()`**！直接把外层正在遍历的列表清零，导致从 1 级点看 2 级 -> 3 级合成树时后半段连线全部丢失！
2. **右侧详情面板无配方文字（[GameShopingPanelCtrl.cs:370-512](file:///Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs/Assembly-CSharp/Moba/GameShopingPanelCtrl.cs#L370-L512)）**：
   - `InitArmDetail(uint armId)` 只拼接基础属性与被动技能描述，**完全没有展示「哪些装备 + 哪些装备合成它」以及「它可继续合成哪些高级装备」**。

#### 实现方案（基包 hook + 热更逻辑）
1. **修复 3 列连线（接管 `GameShopingPanelCtrl::DrawComItemLinks(ShopingItem)`）**：
   - `WemobaPatcher.cs` 在 `GameShopingPanelCtrl::DrawComItemLinks(ShopingItem)` 入口注入 `PrependBoolInterceptVoid` -> `LanHooks.InterceptDrawComItemLinks(GameShopingPanelCtrl shop, ShopingItem item)`（需确保 `linesa`, `linesb`, `itemList` 已为 `public`，已确认原版就是 `public`！）。
   - `InterceptDrawComItemLinks` 使用独立局部 `List<ArmShopingItem>`（绝不复用同一个共享列表）：
     - **向下（材料）**：查找 `item` 的直接材料（Col `c-1`）与二级子材料（Col `c-2`），分别连 `Col 1 <-> Col 2` 与 `Col 0 <-> Col 1`。
     - **向上（可合成）**：查找 `ArmDataBase.GetComposeList(item.itemId)` 的直接上级（Col `c+1`），并**对每个直接上级单独再查其 `GetComposeList`** 连到二级上级（Col `c+2`），彻底修复原版循环清表 Bug！
     - 同时把参与当前合成链的关联格子统一保留微高亮（如 `ShowLinks` 启用 `ll`/`rl`/`lpoint`/`rpoint` 与 `linesa`/`linesb`）。
2. **右侧详情栏显示完整合成公式（后置 Hook `GameShopingPanelCtrl::InitArmDetail(uint)`）**：
   - `WemobaPatcher.cs` 在 `GameShopingPanelCtrl::InitArmDetail(uint)` 每个 `ret` 前插入 `LanHooks.OnPostInitArmDetail(GameShopingPanelCtrl shop, uint armId)`（需确认 `AttrText` 为 `public`，原版已是 `public`）。
   - 拼接效果示例（复用 `AttrText` 滚动区域 `detailView`，自适应所有屏幕比例且零 Prefab 改动）：
     ```text
     [ffd700]【合成配方】[-]
     暴风大剑[94fb46](已有)[-] + 狂热双刃(1100)
       └ 暴风大剑 = 征服者之剑[94fb46](已有)[-] + 铁剑(400)
     当前合成需花费：[ffd700]1550[-] 金币

     [7fd4ff]【可合成装备】[-]
     → 无尽战刃(2850) / 破甲战斧(2650)
     ```
   - 规则细节：
     - **已拥有标记**：精确按背包实际拥有数量逐件消耗匹配（避免同名双小件如两把铁剑只买 1 把却两把都标已有！用 `Dictionary<uint, int>` 拷贝玩家当前 `battleInfo.GetArmList(playerObjId)` 计数逐个扣减）。
     - **1 级小件**：无「合成配方」，显示【可合成装备】（列出 2 级中件，并用括号简列最终 3 级成品名）。
     - **2 级中件**：同时显示【合成配方】（`小件A + 小件B`）与【可合成装备】（`→ 大件X / 大件Y`）。
     - **3 级大件**：显示【合成配方】（直接材料 + 展开子材料）与当前扣减已购散件后的**实际差价**。
     - **同时刷新**：当买/卖装备后 `SelectShopItem` 或 `UpdateArmListShow` 重新打开详情时，因为 `showDetailArmId` 缓存问题，记得在 `ClearArmDetail()` 后重新渲染即可实时更新 `(已有)` 状态。

---

### 4.2 战斗内装备预购（In-Battle Pre-Order）

#### 架构设计（纯本地推荐优先队列，零协议/零 Desync 风险）
- **核心原理**：
  - [MobaGameHeroInfo.cs:810](file:///Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs/Assembly-CSharp/MAMI/MobaGameHeroInfo.cs#L810) 初始化本地玩家 `armRecommendRule` 时传 `useCustomRecommend: true`；AI 人机 [AIPVPArm.cs:52](file:///Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs/Assembly-CSharp/Moba/AIPVPArm.cs#L52) 传 `useCustomRecommend: false`。
  - 因此 Hook **`ArmDataBase::GetCustomRecommendDescList(int iRoleId, int mainlandId, int defaultMainlandId)`** **只影响本地玩家自己的快捷购买与推荐列表**，绝不影响任何 AI 或双端确定性！

#### 状态与交互流
1. **预购状态（`LanHooks.cs`）**：
   - `private static uint _inBattlePreOrderArmId = 0u;`
   - 在开局（`StartBattle` / `HandleMatchInit`）、结束/退出战斗时自动清零 `_inBattlePreOrderArmId = 0u`。
   - 每次本机买装成功（`BattleTradeMsg` / `RefreshLocalShopAndQuickItems`）检查 `battleInfo.GetArmCountInList(playerObjId, _inBattlePreOrderArmId) > 0`：一旦玩家买出了该预购成品，立刻自动清零 `_inBattlePreOrderArmId = 0u` 并提示 `"预购装备已合成"`，恢复按原有出装预设推荐！
2. **商店面板动态挂载「预购 / 取消预购」按钮**：
   - 在 `GameShopingPanelCtrl::OnShow` / `InitArmDetail` / `ClearArmDetail`（通过 `LanHooks` 管理缓存的按钮引用 `_preOrderBtnGo` / `_preOrderBtnLbl`）：
     - 首次打开商店时，从 `shop.buyBtn` 克隆一个兄弟按钮放在 `buyBtn` 左侧（或正上方，避免遮挡 `buyBtn` 和 `sellPriceObject`，自动避让 21:9 布局），绑定 `UIEventListener.Get(_preOrderBtnGo).onClick`。
     - **显隐规则**：
       - 选中商店内普通装备（`opType == OpType.Buy && selShopItem.GetType() == 0 && armId != 0`）且未拥有该成品时显示：
         - 若 `armId == _inBattlePreOrderArmId`：按钮文字 `"取消预购"`（高亮金色边框/底色）；
         - 否则：按钮文字 `"预购"`。
       - 选中底部已购装备（`opType == OpType.Sell`）、属性升级（`Type == 1`）或清空选中时隐藏。
     - **视觉反馈**：
       - 若当前有预购目标，在商店面板中该装备的 `ArmShopingItem` 右上角或名称前加上 `[FFD700][预购][-]` 标记，并在详情顶部显示 `[FFD700]★ 当前已设为预购目标（右上角快捷栏将优先推送其合成小件）[-]`。
3. **接入 `ArmRecommendRule` 强制置顶（零重复写推荐算法！）**：
   - 基包 Hook `ArmDataBase::GetCustomRecommendDescList(int, int, int)` 末尾：
     - 调用 `LanHooks.ApplyPreOrderToCustomRecommendList(List<PVPShopRecommendDesc> list)`：
     - 当 `_inBattlePreOrderArmId != 0` 且当前是战斗中且玩家尚未拥有 `_inBattlePreOrderArmId`：
       - 从 `list` 中先移除重复项（若已有该 `wArmID`），再将其作为 **`index 0`** 插入（`bQuickBuy = 1, bListID_X = 3, bListID_Y = 1`），其余条目 `bListID_Y` 顺延。
   - **提权要求**：在 `WemobaPatcher.cs` 中将 `MAMI.MobaGameHeroInfo::armRecommendRule`（`private`）和 `Moba.ArmRecommendRule::bQuickItemsReady`（`private`）提权为 `public`（注意：**`MobaGameHeroInfo` / `ArmRecommendRule` 若继承 `MonoBehaviour`，提权字段必须设 `fd.IsNotSerialized = true` 并通过 `--verify-notserialized`**！实查：`ArmRecommendRule` 是纯 C# 类非 `MonoBehaviour`，`MobaGameHeroInfo` 需确认基类并保险加 `IsNotSerialized = true`）。
   - **点击「预购 / 取消预购」时即时刷新快捷栏**：
     ```csharp
     public static void SetInBattlePreOrderArm(GameShopingPanelCtrl shop, uint armId)
     {
         _inBattlePreOrderArmId = (_inBattlePreOrderArmId == armId) ? 0u : armId;
         MAMI.MobaGameHeroInfo heroInfo = (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null)
             ? CoreEntry.uiMgr.DataRoot.gameHeroInfo : null;
         if (heroInfo != null && heroInfo.armRecommendRule != null)
         {
             heroInfo.armRecommendRule.bQuickItemsReady = false;
             heroInfo.ForceUpdateQuickItems();
         }
         if (shop != null)
         {
             // 刷新按钮文案与商店列表状态
             shop.UpdateShopListStatus();
             RefreshPreOrderButtonUI(shop, armId);
         }
     }
     ```
   - **额外注意 `ArmRecommendRule::UpdateQuickItemRecommendList` (`L515-525`) 的 `chkHistory` 坑**：
     - 如果玩家之前买过并卖掉过某件装备，原版 `chkHistory = true` 会因为 `historyRecordCount >= brotherNum` 跳过它！
     - 因此在 `LanHooks` 置顶预购装备时，若 `item.itemId == _inBattlePreOrderArmId`，给 `ArmRecommendRule::UpdateQuickItemRecommendList`（或设置其 `brotherNum = historyCount + 1`）保证即使以前买过又卖了、再次手动预购也**100% 能在快捷栏弹出来**！

---

## 合入优先级与验证清单（供合入对话使用）

1. **推荐合入顺序**：
   - **第 1 批（宝石闭环 M1 + M2）**：先落 `EnsureGemPages` 钳 5 级 + `LanProtocol`/`WemobaLanSession`/`WemobaPatcher` `stone_ids` 同步 + `SchemeSelectItemCtrl` 切页修复。
   - **第 2 批（商店体验闭环 M4）**：先修 `GameShopingPanelCtrl::DrawComItemLinks` 连线清表 Bug + `InitArmDetail` 合成公式文本，再加「预购 / 取消预购」按钮与 `ArmRecommendRule` 置顶。
   - **第 3 批（备战便捷入口 M3）**：补 `HandleMatchInit` `OwnerPlayerID` 对齐 + 联机选人界面「出装预设」直达按钮。
2. **静态与打包门禁**：
   - `client-patch/build.sh` 编译 `WemobaLanRuntime.dll` & `WemobaPatcher.exe` 零报错。
   - 运行 `--verify-notserialized` 验证所有新提权字段均标记 `IsNotSerialized = true`（零 Unity 序列化偏移）。
   - 核验所有注入 hook 为 `public static`、零泛型 `MethodSpec`（Mono 2.0 Gate 1c）。
3. **联机确定性复核**：
   - M2 宝石：双端开局第 1 帧打印 `slot -> heroId -> stoneIds` 确认全员一致；真人自定义 5 级宝石生效、人机后台默认生效、任何 UI 均看不到 9 级宝石。
   - M3/M4 装备预设/预购/合成路径：均为纯本地 UI 与本地快捷栏排序，确认 `AIPVPArm` 与锁步指令集零改动。
