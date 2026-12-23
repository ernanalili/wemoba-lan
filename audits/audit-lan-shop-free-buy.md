# 联机局内商店「只能买推荐装备、不能自由购买/出售装备」全链路根因审计与精准补丁蓝图

- **审计日期**：2026-12-23
- **审计底盘**：`game-adventure-v55-merged-a16.apk` (`assets/bin/Data/Managed/Assembly-CSharp.dll`)
- **审计范围**：HUD 快捷推荐购买（`QuickBuyItem` / `MAMI.MobaGameHeroInfo`）、局内商店面板（`Moba.GameShopingPanelCtrl` / `ShopingSelectItemHandler` / `ArmShopingItem` / `AttrArmShopingItem` / `Moba.ArmItem`）、底层装备与属性交易状态机（`Moba.BattleInfo` / `ArmBuffLocal` / `ArmSkillLocal` / `MAMI_Logic.ActorInfo`）、联机侧信道拦截与权威帧执行（`WemobaPatcher.cs` / `LanHooks.cs` / `WemobaLanLockstepDriver.cs` / `WemobaLanSession.cs`）。
- **工作区隔离状态**：全部原型编译与 5 道静态门禁均在 `/tmp/gemini_shop_free_buy` 独立副本内完成并已彻底删除，工作区内所有 `.cs` / `.ts` / `build.sh` / `.apk` **零修改**。

---

## 一、核心结论（一句话定性）

2026-12-23 真机 5v5 无限火力（`1913`）联机实测中「局内只能点 HUD 快捷推荐买装、打开商店面板后无法自由选购任何其他装备」的 **100% 实锤主根因** 并非走了官服发包分支，而是 **`LanHooks::InterceptShopBuy(GameShopingPanelCtrl shop)` 调错了 `ShopingSelectItemHandler` 的选中槽位读取方法**——把原版 `GameShopingPanelCtrl::_Buy()` 读取商店商品格选中项的 **`selHandler.GetSelShopItemId()`**（`RVA 0x355002`）误写成了读取底部 6 格已购装备出售栏的 **`selHandler.GetSelArmItemId()`**（`RVA 0x354eea`）；与此同时，属性页签购买拦截器 `LanHooks::InterceptShopBuyAttr` 也犯了同一错误且漏掉了 `GetNextAttrArmID` 升级链解析，并伴随原版 `ClearSelArmItem()` 粘贴错误及双击购买时序竞态等 3 处连带隐患。

---

## 二、全操作调用链精确对比矩阵

| 操作入口 | UI 触发与方法调用链（`Assembly-CSharp.dll` RVA） | 联机修复前表现 | 根因定位 | 修复后权威帧同步路径 |
| :--- | :--- | :--- | :--- | :--- |
| **HUD 快捷推荐购买** | `QuickBuyItem::OnClick` (`0x33cf6c`) → `MobaGameHeroInfo::SendQuickBuyArm(GameObject, int32, uint32)` (`0x3322ad`) → `AddPendingBuyArmID` (`0x332378`) → `SendQuickBuyArm(uint32 armId)` (`0x332494`) → `LanHooks::InterceptQuickBuyArm(uint armId)` | **正常可用**（但缺 `CanBuyWare`/缺钱前置拦截及买后 `TriggerBuyArmEfx` 流光消费） | `ldarg.1` 直接传入推荐槽的 `armId`，**完全不经过 `GameShopingPanelCtrl.selHandler`** | `QueueExtCommand(ExtCmdId.BUY_ARM=16, armId)` → 所有真机同一 `fb.FrameNo` 执行 `BattleInfo::BuyArm` |
| **商店面板自由买小件（点「购买」按钮）** | `ArmShopingItem::OnClick` (`0x351324`) → `selHandler.SelectShopingPos` (`0x354f5c`) 写入 `selShopItem` 并置 `opType=OpType.Buy(1)` → 点 `buyBtn` → `Commit` (`0x3547de`) → `Buy` (`0x354a54`) → `_Buy()` (`0x35480c`) → `LanHooks::InterceptShopBuy` | **完全失效**（未点过底部已购栏时静默无反应；点过底部已购栏后误买已购旧装备） | **`BUG-SHOP-01`**：`InterceptShopBuy` 误调 `GetSelArmItemId()`（读 `selArmItem`，恒为 `0u` 或残留旧装备），而非 `GetSelShopItemId()`（读 `selShopItem`） | 改为读取 `GetSelShopItemId()` + 本地提示校验 → `QueueExtCommand(ExtCmdId.BUY_ARM=16, armId)` |
| **商店面板合成树买中件/大件（含 6 格满格合成）** | 点击分类列表或右侧合成树上下游图标（均绑定 `ArmShopingItem`）→ `_Buy()` (`0x35480c`) → `LanHooks::InterceptShopBuy` | **完全失效**（同上被 `GetSelArmItemId()==0u` 吞掉） | 同 `BUG-SHOP-01`；修复后 `BattleInfo::GetItemRealPrice` 自动抵扣背包已有子件价格，`HasAnyMaterial==true` 时允许 6/6 满格直接吞子件合成大件 | `QueueExtCommand(ExtCmdId.BUY_ARM=16, armId)` → 全端同步扣除差价、移除子件、添加成品 |
| **商店面板双击快速买装 / 买属性** | `ArmShopingItem::OnClick` (`0x351324 @ IL_004a`) 先调 `DoubleClick(_pos, this)` → `DoubleClickShopItem` (`0x353a73`) → `_Buy()` / `_BuyAttr()`，随后 `IL_0079` 才调 `SelectShopingPos` | **失效 + 竞态隐患**：买完清选后快速双击其他装备时，`DoubleClickShopItem` 执行时尚未更新 `selShopItem` | `BUG-SHOP-01` + **`BUG-SHOP-04`**：双击回调早于选中回调执行 | 在 `DoubleClickShopItem` 头部注入 `OnPreDoubleClickShopItem` 先执行 `SelectShopingPos(item.Pos, item)` |
| **商店「属性」页签买属性书** | `AttrArmShopingItem::OnClick` (`0x3515e8`) → `SelectShopingPos` → `Commit` → `Buy` (`GetSelShopItemType()==1`) → `_BuyAttr()` (`0x354c5c`) → `LanHooks::InterceptShopBuyAttr` | **完全失效** | **`BUG-SHOP-02`**：`AttrArmShopingItem.itemId` 存的是当前已拥有等级 ID（0 级时为 `0u`），必须通过 `attrList[GetSelectShopingPos()].Type` + `battleInfo.GetNextAttrArmID(playerObjId, type)` 取下一档 ID | 解析 `nextAttrId` → `QueueExtCommand(ExtCmdId.BUY_ATTR_ARM=18, nextAttrId)` → 全端执行 `BattleInfo::BuyAttrArm` |
| **商店底部 6 格已购栏「出售」装备** | `Moba.ArmItem::OnClick` (`0x34f496`) → `SelectArmListPos` (`0x354e50`) 写入 `selArmItem` 并置 `opType=OpType.Sell(2)`、按钮文案变「出售」→ 点 `buyBtn` → `Commit` → `Sell` (`0x354c4a`) → `_Sell()` (`0x354a8c`) → `LanHooks::InterceptShopSell` | **可触发出售，但选中框与 `selArmItem` 残留** | **`BUG-SHOP-03`**：原版 `ShopingSelectItemHandler::ClearSelArmItem()` (`0x354f0c`) 粘贴错误，清的是 `selShopItem` 而从未清 `lstSelArmItem` / `selArmItem` / `opType` | Hook 修复 `ClearSelArmItem()` + 统一 `ClearShopSelectionAndDetail` → `ExtCmdId.SELL_ARM=17` 全端 75% 折价退钱并卸除属性/Buff/主动技能 |
| **撤回（Undo）操作** | 全量扫描 `GameShopingPanelCtrl`（38 字段 / 97 方法）与 `BattleInfo`（98 方法） | **原版无此功能** | 《全民超神》v1.21.1 原版客户端 UI 与协议层均不存在「撤回购买」按钮、历史栈或回滚接口 | 无需处理（符合原版设计） |

---

## 三、反汇编 CIL 实锤证据（`Assembly-CSharp.dll`）

### 3.1 `BUG-SHOP-01`（P0 主根因）：`GetSelShopItemId()` vs `GetSelArmItemId()` 槽位混淆

`Moba.GameShopingPanelCtrl/ShopingSelectItemHandler` 内部维护**两套完全独立**的选中引用：
1. **商店商品目录选中项 `selShopItem`（`Moba.ShopingItem`）**：点击商店列表或合成树节点时由 `SelectShopingPos` (`RVA 0x354f5c`) 赋值，通过 **`GetSelShopItemId()`** (`RVA 0x355002`) 读取：
   ```cil
   // ShopingSelectItemHandler::GetSelShopItemId (RVA 0x355002)
   IL_0000: ldarg.0
   IL_0001: ldfld class Moba.ShopingItem Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::selShopItem
   IL_0006: ldnull
   IL_0007: call bool [UnityEngine]UnityEngine.Object::op_Equality(class [UnityEngine]UnityEngine.Object, class [UnityEngine]UnityEngine.Object)
   IL_000c: brfalse IL_0013
   IL_0011: ldc.i4.0
   IL_0012: ret
   IL_0013: ldarg.0
   IL_0014: ldfld class Moba.ShopingItem Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::selShopItem
   IL_0019: ldfld unsigned int32 Moba.ShopingItem::itemId
   IL_001e: ret
   ```
2. **底部 6 格背包已购装备选中项 `selArmItem`（`Moba.ArmItem`）**：**仅**在点击商店底部已拥有装备槽准备出售时由 `Moba.ArmItem::OnClick` (`RVA 0x34f496`) → `SelectArmListPos` (`RVA 0x354e50`) 赋值，通过 **`GetSelArmItemId()`** (`RVA 0x354eea`) 读取：
   ```cil
   // ShopingSelectItemHandler::GetSelArmItemId (RVA 0x354eea)
   IL_0000: ldarg.0
   IL_0001: ldfld class Moba.ArmItem Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::selArmItem
   ...
   IL_0014: ldfld class Moba.ArmItem Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::selArmItem
   IL_0019: ldfld unsigned int32 Moba.ArmItem::itemId
   IL_001e: ret
   ```
3. 原版 `GameShopingPanelCtrl::_Buy()` (`RVA 0x35480c`) 在单机分支（`IL_0029`）与官服网络分支（`IL_01aa`）中读取的都是 **`GetSelShopItemId()`**：
   ```cil
   // GameShopingPanelCtrl::_Buy (RVA 0x35480c)
   IL_0023: ldarg.0
   IL_0024: ldfld class Moba.GameShopingPanelCtrl/ShopingSelectItemHandler Moba.GameShopingPanelCtrl::selHandler
   IL_0029: callvirt instance unsigned int32 Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::GetSelShopItemId()
   IL_002e: stloc.1
   ```
   而 `LanHooks.cs` 原代码第 1001 行写成了 `uint armId = shop.selHandler.GetSelArmItemId();`。玩家打开商店点击任意商品再点「购买」时，`selArmItem` 始终为 `null`，`GetSelArmItemId()` 恒返回 `0u`，下一行 `if (armId == 0u) return true;` 直接静默拦截返回，既不入队帧指令也不弹任何提示；而 HUD 快捷推荐装备走 `MobaGameHeroInfo::SendQuickBuyArm(uint armId)` (`RVA 0x332494`) 直接由参数传入 `armId`，不读 `selHandler`，这就完美解释了真机实测「只能买快捷推荐装备、商店内自由选任何装备都买不了」的现象。

### 3.2 `BUG-SHOP-02`（P0）：属性页签 `_BuyAttr` 升级 ID 解析机制

原版 `GameShopingPanelCtrl::_BuyAttr()` (`RVA 0x354c5c`) 并不读 `itemId`（因为 `InitAttrArmShopList` @ `RVA 0x3530a8` 和 `UpdateAttrArmShopListStatus` @ `RVA 0x3532c4` 把 `AttrArmShopingItem.itemId` 设为 `battleInfo.GetAttrArmID(objID, type)`，即当前已购等级 ID，初始未购买时恒为 `0u`），而是读取选中下标 `GetSelectShopingPos()` 对应的 `attrList[pos].Type`，再向 `BattleInfo::GetNextAttrArmID(int playerObjId, AttrType type)` (`RVA 0xc3e88`) 查询下一等级属性书 ID：
```cil
// GameShopingPanelCtrl::_BuyAttr (RVA 0x354c5c)
IL_0023: ldarg.0
IL_0024: ldfld class Moba.GameShopingPanelCtrl/ShopingSelectItemHandler Moba.GameShopingPanelCtrl::selHandler
IL_0029: callvirt instance int32 Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::GetSelectShopingPos()
IL_002e: stloc.1
...
// 取 this.attrList[pos].Type -> CoreEntry.gameContext.battleInfo.GetNextAttrArmID(playerObjId, attrType)
```
原 `LanHooks::InterceptShopBuyAttr` 同样误调了 `shop.selHandler.GetSelArmItemId()`，导致属性强化页签在联机下 100% 无法购买。

### 3.3 `BUG-SHOP-03`（P1）：原版 `ShopingSelectItemHandler::ClearSelArmItem()` 粘贴 Bug

反汇编 `ShopingSelectItemHandler::ClearSelArmItem()` (`RVA 0x354f0c`) 可见，官方原版程序员在编写该方法时直接复制粘贴了 `ClearSelShopItem()` (`RVA 0x355042`) 而忘了改字段名：
```cil
// ShopingSelectItemHandler::ClearSelArmItem (RVA 0x354f0c) —— 原版 Bug：误清了 lstSelShopItem / selShopItem！
IL_0000: ldarg.0
IL_0001: ldfld class Moba.ShopingItem Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::lstSelShopItem
...
IL_002f: stfld class Moba.ShopingItem Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::selShopItem
IL_0036: stfld int32 Moba.GameShopingPanelCtrl/ShopingSelectItemHandler::selectShopingItemPos
```
导致调用 `ClearAllSelItem()` (`RVA 0x35507f`) 时，`lstSelArmItem` 的黄色高亮框从不取消（未调 `ArmItem::OnDeSel`），`selArmItem` 与 `selectArmItemPos` 从不置空。通过 `PrependBoolInterceptVoid` 接管 `ClearSelArmItem()` 清理 `lstSelArmItem`、`deselArmItemFunc`、`selArmItem = null`、`selectArmItemPos = -1`，并在买卖完成后重置 `shop.opType = (GameShopingPanelCtrl.OpType)0`，即可彻底根除底部背包栏残留高亮与操作态错乱。

### 3.4 `BUG-SHOP-04`（P1）：双击购买时序竞态、提示反馈与快捷流光队列清理

1. **双击购买时序**：`ArmShopingItem::OnClick()` (`RVA 0x351324`, 双击窗口 `duration = 400ms`) 在 `IL_004a` 先调用 `DoubleClick(_pos, this)`（触发 `GameShopingPanelCtrl::DoubleClickShopItem` → `_Buy()`），到 `IL_0079` 才调用 `SelectShopingPos(_pos, this)`。当上一次购买刚清空 `selShopItem` 后玩家直接快速双击新装备时，首次点击虽已选中，但若中途 `ClearAllSelItem()` 在权威帧回包时触发（点击与帧回包交错），第 2 次点击触发 `DoubleClickShopItem(item)` 时 `selShopItem` 会为空。在 `DoubleClickShopItem` 入口注入 `OnPreDoubleClickShopItem(shop, item)` 先执行 `shop.selHandler.SelectShopingPos(item.Pos, item)` 即可 100% 消除该竞态。
2. **交易限制与缺钱/满格提示**：对齐原版 `_Buy()` / `_Sell()`，补充 `CanBuyWare()`（大乱斗 `1908` 离开泉水/阵亡前禁买状态提示 `"1612"` / `"1617"`）、缺钱系统提示 `"1091"`（金币不足）及无合成子件且 6 格已满提示（`"装备栏已满"`）。所有前置检查仅用于本地即时 UI 反馈与拦截无效包，权威帧执行层仍保留确定性价格/槽位校验。
3. **快捷购买流光与 Pending 列表回收**：`QuickBuyItem::OnClick` 调 `SendQuickBuyArm(GameObject, int, uint)` 时会向 `MobaGameHeroInfo.QuickBuyArmPendingList` (`List<TriggerQuickBuyEfx>`) 追加记录，原版 `QuerySlotIndexByArmID` / `QueryUIObjByArmID` 只读不删；在本地槽位权威帧买装成功刷新 UI 时调用 `ghi.TriggerBuyArmEfx(boughtArmId)` 并移除已匹配的 `QuickBuyArmPendingList` 项，既还原原版购买流光特效又防止长局列表累积。

---

## 四、红蓝双方对等性与多真人权威帧零 Desync 验证

1. **红蓝双方 100% 对等**：
   - `WemobaLanLockstepDriver::Start()` 按 `MySlot`（蓝方 `0..teamSize-1`，红方 `teamSize..2*teamSize-1`）精确绑定 `mBattle.PlayerManager.SetControlPlayerId(MySlot + 1)`、`SetControlTeamType(Blue/Red)`、`CoreEntry.gameContext.battleTeamType`、`CoreEntry.gameContext.OwnerPlayerObjID = myControlledActor.ActorId`，并对本机英雄调用 `equipSys.InitPlayerArmShop(myControlledActor.actorInfo)` 与 `LanHooks.FilterEquipArmAI(equipSys)`（禁用所有真人英雄的 AI 自动买装 `AIPVPArm`）。
   - `GameShopingPanelCtrl::getPlayerObjID()` → `BattleInfo::getPlayerObjID()` (`RVA 0xc43c4`) 与 `BattleUitls::GetOwnerControlledActor()` (`RVA 0x2afeb8`) 均基于 `PlayerManager.GetControlPlayer()` 返回本机控制的英雄，无论蓝方（Team 1）还是红方（Team 2）真人玩家，商店价格抵扣、金币读取、背包槽位展示与主动装备栏均 100% 指向本机英雄。
2. **多真人权威帧 100% 确定性（零 Desync）**：
   - 买装（`ExtCmdId.BUY_ARM = 16`）、卖装（`ExtCmdId.SELL_ARM = 17`）、买属性（`ExtCmdId.BUY_ATTR_ARM = 18`）全部通过 `WemobaLanSession.QueueExtCommand` 发往帧同步服，在 `ExecuteSingleAuthoritativeFrame(fb)` 中按服务器广播的同一 `fb.FrameNo` 与 `sc.PlayerSlot` 顺序在所有客户端对称调用 `ExecuteExtendedFrameCommand`。
   - `WemobaLanSession::HandleMatchInit` 已在全端统一设置 `MobaGameType.gameType = 0`、`BattleServerLogicCtrl.Default = false` 及相同的 `BattleServerLogicCtrl.iMapID` / `matchType`：
     - `BattleInfo::AddArm` (`RVA 0xc3bf0`) / `RemoveArm` (`RVA 0xc3b7c`) 在全端走完全一致的 `ArmBuffLocal`（直接操作 `BuffGroupMgr` @ `RVA 0x28bb48`）与 `ArmSkillLocal`（直接操作 `SkillGroupMgr` @ `RVA 0x28bf08`，主动装备技能同步挂载/卸载）；
     - `BattleInfo::ApplyArmAttrib` (`RVA 0xc4784 @ IL_0046..IL_005c`) 对无限火力（`iMapID == 1913 && matchType == 9`）的生命值加成缩放系数在全端完全一致；
     - **小件合成大件**：`BattleInfo::BuyArm` (`RVA 0xc421c`) 内部在所有客户端以相同的背包顺序匹配并扣除已有子件（`RemoveArm` + `ApplyArmAttrib(..., -1)`），计算一致的差价 `modMoney` 累加至 `aInfo.ConsumeMoney`，即使当前已满 6 格只要拥有任意子件（`HasAnyMaterial == true`）亦可一次合成；
     - **出售折价**：`BattleInfo::SellArm` (`RVA 0xc4338`) 按 `Floor(GetItemRealPrice * 0.75f)` 计算退还金币累加至 `aInfo.SellMoney`，`ActorInfo::get_Money()` (`RVA 0x898ac`) 在全端计算出完全相同的剩余金币；
     - 在 `ExecuteExtendedFrameCommand` 中统一使用 `int objId = (aInfo.behavior != null) ? aInfo.behavior.objID : actor.ActorId;` 传给 `bInfo.GetItemRealPrice(objId, armId)`，与 `BattleInfo::BuyArm` 内部键完全对齐；UI 刷新 `RefreshLocalShopAndQuickItems` 严格受 `if (isLocalSlot)` 保护，绝不污染远端逻辑状态。

---

## 五、可直接粘贴合入的精准补丁蓝图（3 个文件，0 新增 `PromoteVisibility`）

> 说明：`Moba.GameShopingPanelCtrl`（及其嵌套类 `ShopingSelectItemHandler`、`OpType`）与 `MAMI.MobaGameHeroInfo` 已在现有 `WemobaPatcher.cs` 的 `PromoteVisibility` 列表中，`BattleInfo` / `ShopingItem` / `AttrArmShopingItem` 所用成员均为原生 `public`，**无需改动 `PromoteVisibility`**。

### 5.1 `wemoba-lan/client-patch/patcher/WemobaPatcher.cs`

定位到 `ApplyFeatureAHooks` 内的 `// H-11: Side-channel inputs -> Lockstep extended commands (16..21)`（约第 1110 行），将 `TypeDefinition shopCtrl = RequireType(mod, "Moba.GameShopingPanelCtrl");` 所在 4 行替换为：

```csharp
            TypeDefinition shopCtrl = RequireType(mod, "Moba.GameShopingPanelCtrl");
            PrependVoidCall(
                RequireMethod(shopCtrl, "DoubleClickShopItem", 1),
                ImportHook(mod, hooksType, "OnPreDoubleClickShopItem", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );
            PrependBoolInterceptVoid(RequireMethod(shopCtrl, "_Buy", 0), ImportHook(mod, hooksType, "InterceptShopBuy", 1), Instruction.Create(OpCodes.Ldarg_0));
            PrependBoolInterceptVoid(RequireMethod(shopCtrl, "_Sell", 0), ImportHook(mod, hooksType, "InterceptShopSell", 1), Instruction.Create(OpCodes.Ldarg_0));
            PrependBoolInterceptVoid(RequireMethod(shopCtrl, "_BuyAttr", 0), ImportHook(mod, hooksType, "InterceptShopBuyAttr", 1), Instruction.Create(OpCodes.Ldarg_0));

            TypeDefinition shopSelHandler = RequireType(mod, "Moba.GameShopingPanelCtrl/ShopingSelectItemHandler");
            PrependBoolInterceptVoid(
                RequireMethod(shopSelHandler, "ClearSelArmItem", 0),
                ImportHook(mod, hooksType, "InterceptClearSelArmItem", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
```

### 5.2 `wemoba-lan/client-patch/runtime/LanHooks.cs`

定位到 `// ---------------- Side-Channel Lockstep Interceptors (16..21) ----------------`（约第 981–1034 行），将 `InterceptQuickBuyArm`、`InterceptShopBuy`、`InterceptShopSell`、`InterceptShopBuyAttr` 四个方法整体替换为：

```csharp
        // ---------------- Side-Channel Lockstep Interceptors (16..21) ----------------

        private static void ShowShopSysTipByKey(string key, string fallbackText)
        {
            try
            {
                string msg = (CoreEntry.dataMgr != null) ? CoreEntry.dataMgr.GetString(key) : null;
                if (string.IsNullOrEmpty(msg))
                {
                    msg = fallbackText;
                }
                if (!string.IsNullOrEmpty(msg))
                {
                    TipsMgr.ShowSysTips(msg, null, string.Empty, 1.5f);
                }
            }
            catch
            {
            }
        }

        private static void ShowShopCenterBlockedTip(string key, string fallbackText)
        {
            try
            {
                string msg = (CoreEntry.dataMgr != null) ? CoreEntry.dataMgr.GetString(key) : null;
                if (string.IsNullOrEmpty(msg))
                {
                    msg = fallbackText;
                }
                if (!string.IsNullOrEmpty(msg))
                {
                    TipsMgr.ShowTransParentTips(
                        msg,
                        new Color(0.99607843f, 0.99607843f, 0.99607843f),
                        new Vector3(0f, -180f, 0f),
                        1.0f,
                        string.Empty
                    );
                }
            }
            catch
            {
            }
        }

        private static bool CanTradeInCurrentOnlineBattle()
        {
            if (BattleUitls.IsRANDOMPVP())
            {
                return CoreEntry.gameContext != null &&
                       CoreEntry.gameContext.battleInfo != null &&
                       CoreEntry.gameContext.battleInfo.m_bPVPCanBuyWare;
            }
            return true;
        }

        public static bool InterceptClearSelArmItem(GameShopingPanelCtrl.ShopingSelectItemHandler handler)
        {
            if (handler == null)
            {
                return true;
            }
            try
            {
                if (handler.lstSelArmItem != null)
                {
                    handler.lstSelArmItem.OnDeSel();
                    if (handler.deselArmItemFunc != null)
                    {
                        handler.deselArmItemFunc(handler.lstSelArmItem);
                    }
                    handler.lstSelArmItem = null;
                }
                handler.selArmItem = null;
                handler.selectArmItemPos = -1;
            }
            catch
            {
            }
            return true;
        }

        public static void ClearShopSelectionAndDetail(GameShopingPanelCtrl shop)
        {
            if (shop == null)
            {
                return;
            }
            try
            {
                if (shop.selHandler != null)
                {
                    shop.selHandler.ClearAllSelItem();
                }
                shop.opType = (GameShopingPanelCtrl.OpType)0;
                shop.ClearArmDetail();
                shop.DisableLines();
            }
            catch
            {
            }
        }

        public static void OnPreDoubleClickShopItem(GameShopingPanelCtrl shop, ShopingItem item)
        {
            if (shop == null || shop.selHandler == null || item == null)
            {
                return;
            }
            try
            {
                shop.selHandler.SelectShopingPos(item.Pos, item);
            }
            catch
            {
            }
        }

        public static bool InterceptQuickBuyArm(uint armId)
        {
            if (!WemobaLanSession.IsOnlineGame || WemobaLanSession.IsExecutingFrameCmd)
            {
                return false;
            }
            if (armId == 0u) return true;
            if (!CanTradeInCurrentOnlineBattle())
            {
                ShowShopCenterBlockedTip("1612", "当前状态无法购买装备");
                return true;
            }
            BattleActor owner = BattleUitls.GetOwnerControlledActor();
            BattleInfo bInfo = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
            if (owner == null || owner.actorInfo == null || bInfo == null)
            {
                return true;
            }
            int objId = (owner.actorInfo.behavior != null) ? owner.actorInfo.behavior.objID : owner.ActorId;
            if (objId == 0) return true;
            uint money = (uint)Math.Max(0, owner.actorInfo.Money);
            uint realPrice = bInfo.GetItemRealPrice(objId, armId);
            if (realPrice > money)
            {
                return true;
            }
            if (!bInfo.HasAnyMaterial(objId, armId) && bInfo.GetAllArmCount(objId) >= 6)
            {
                return true;
            }
            WemobaLanSession.QueueExtCommand(ExtCmdId.BUY_ARM, (int)armId, 0, 0);
            return true;
        }

        public static bool InterceptShopBuy(GameShopingPanelCtrl shop)
        {
            if (!WemobaLanSession.IsOnlineGame || WemobaLanSession.IsExecutingFrameCmd)
            {
                return false;
            }
            if (shop == null || shop.selHandler == null) return true;
            if (!shop.CanBuyWare())
            {
                ShowShopCenterBlockedTip("1612", "当前状态无法购买装备");
                return true;
            }
            uint armId = shop.selHandler.GetSelShopItemId();
            if (armId == 0u) return true;

            int playerObjId = shop.getPlayerObjID();
            BattleInfo bInfo = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
            if (playerObjId == 0 || bInfo == null)
            {
                return true;
            }
            uint realPrice = bInfo.GetItemRealPrice(playerObjId, armId);
            uint money = shop.getPlayerMoney();
            if (realPrice > money)
            {
                ShowShopSysTipByKey("1091", "金币不足");
                return true;
            }
            if (!bInfo.HasAnyMaterial(playerObjId, armId) && bInfo.GetAllArmCount(playerObjId) >= 6)
            {
                TipsMgr.ShowSysTips("装备栏已满", null, string.Empty, 1.5f);
                return true;
            }
            WemobaLanSession.QueueExtCommand(ExtCmdId.BUY_ARM, (int)armId, 0, 0);
            return true;
        }

        public static bool InterceptShopSell(GameShopingPanelCtrl shop)
        {
            if (!WemobaLanSession.IsOnlineGame || WemobaLanSession.IsExecutingFrameCmd)
            {
                return false;
            }
            if (shop == null || shop.selHandler == null) return true;
            if (!shop.CanBuyWare())
            {
                ShowShopCenterBlockedTip("1617", "当前状态无法出售装备");
                return true;
            }
            uint armId = shop.selHandler.GetSelArmItemId();
            if (armId == 0u) return true;
            WemobaLanSession.QueueExtCommand(ExtCmdId.SELL_ARM, (int)armId, 0, 0);
            ClearShopSelectionAndDetail(shop);
            return true;
        }

        public static bool InterceptShopBuyAttr(GameShopingPanelCtrl shop)
        {
            if (!WemobaLanSession.IsOnlineGame || WemobaLanSession.IsExecutingFrameCmd)
            {
                return false;
            }
            if (shop == null || shop.selHandler == null) return true;
            if (!shop.CanBuyWare())
            {
                ShowShopCenterBlockedTip("1612", "当前状态无法购买属性");
                return true;
            }
            int pos = shop.selHandler.GetSelectShopingPos();
            if (shop.attrList == null || pos < 0 || pos >= shop.attrList.Length || shop.attrList[pos] == null)
            {
                return true;
            }
            int playerObjId = shop.getPlayerObjID();
            BattleInfo bInfo = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
            if (playerObjId == 0 || bInfo == null)
            {
                return true;
            }
            AttrType attrType = shop.attrList[pos].Type;
            uint nextAttrId = bInfo.GetNextAttrArmID(playerObjId, attrType);
            if (nextAttrId == 0u)
            {
                return true;
            }
            uint nextPrice = bInfo.GetNextAttrArmPrice(playerObjId, attrType);
            if (nextPrice > shop.getPlayerMoney())
            {
                ShowShopSysTipByKey("1091", "金币不足");
                return true;
            }
            WemobaLanSession.QueueExtCommand(ExtCmdId.BUY_ATTR_ARM, (int)nextAttrId, 0, 0);
            return true;
        }
```

### 5.3 `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs`

1. 定位到 `ExecuteExtendedFrameCommand` 内的 `ExtCmdId.BUY_ARM` / `SELL_ARM` / `BUY_ATTR_ARM` 三个分支（约第 924–980 行），替换为：

```csharp
                    case ExtCmdId.BUY_ARM:
                    {
                        uint armId = (uint)cs.t1;
                        uint money = (uint)Math.Max(0, aInfo.Money);
                        BattleInfo bInfo = CoreEntry.gameContext != null ? CoreEntry.gameContext.battleInfo : null;
                        if (bInfo != null)
                        {
                            int objId = (aInfo.behavior != null) ? aInfo.behavior.objID : actor.ActorId;
                            uint realPrice = bInfo.GetItemRealPrice(objId, armId);
                            if (realPrice <= money)
                            {
                                int modMoney = 0;
                                if (bInfo.BuyArm(armId, aInfo, money, ref modMoney))
                                {
                                    aInfo.ConsumeMoney += modMoney;
                                    if (isLocalSlot)
                                    {
                                        RefreshLocalShopAndQuickItems(armId, true, false);
                                    }
                                }
                            }
                        }
                        break;
                    }
                    case ExtCmdId.SELL_ARM:
                    {
                        uint armId = (uint)cs.t1;
                        uint money = (uint)Math.Max(0, aInfo.Money);
                        BattleInfo bInfo = CoreEntry.gameContext != null ? CoreEntry.gameContext.battleInfo : null;
                        if (bInfo != null)
                        {
                            int modMoney = 0;
                            if (bInfo.SellArm(armId, aInfo, money, ref modMoney))
                            {
                                aInfo.SellMoney += modMoney;
                                if (isLocalSlot)
                                {
                                    RefreshLocalShopAndQuickItems(0u, false, false);
                                }
                            }
                        }
                        break;
                    }
                    case ExtCmdId.BUY_ATTR_ARM:
                    {
                        uint attrArmId = (uint)cs.t1;
                        uint money = (uint)Math.Max(0, aInfo.Money);
                        BattleInfo bInfo = CoreEntry.gameContext != null ? CoreEntry.gameContext.battleInfo : null;
                        if (bInfo != null)
                        {
                            int modMoney = 0;
                            if (bInfo.BuyAttrArm(attrArmId, aInfo, money, ref modMoney))
                            {
                                aInfo.ConsumeMoney += modMoney;
                                if (isLocalSlot)
                                {
                                    RefreshLocalShopAndQuickItems(attrArmId, true, true);
                                }
                            }
                        }
                        break;
                    }
```

2. 定位到文件末尾 `RefreshLocalShopAndQuickItems` 方法（约第 1045–1078 行），替换为：

```csharp
        private static void RefreshLocalShopAndQuickItems(uint boughtArmId, bool isBuy, bool isAttrBuy)
        {
            try
            {
                if (FmodMgr.Instance != null)
                {
                    FmodMgr.Instance.PlayOneShot(isBuy ? "AudioEvent/General/Equipment" : "AudioEvent/General/Good");
                }
                if (CoreEntry.uiMgr != null && CoreEntry.uiMgr.DataRoot != null && CoreEntry.uiMgr.DataRoot.gameHeroInfo != null)
                {
                    MobaGameHeroInfo ghi = CoreEntry.uiMgr.DataRoot.gameHeroInfo;
                    ghi.ForceUpdateQuickItems();
                    if (isBuy && !isAttrBuy && boughtArmId > 0u)
                    {
                        ghi.TriggerBuyArmEfx(boughtArmId);
                        if (ghi.QuickBuyArmPendingList != null)
                        {
                            for (int i = ghi.QuickBuyArmPendingList.Count - 1; i >= 0; i--)
                            {
                                if (ghi.QuickBuyArmPendingList[i].quickBuyArmID == boughtArmId)
                                {
                                    ghi.QuickBuyArmPendingList.RemoveAt(i);
                                }
                            }
                        }
                        LanHooks.BroadcastTyped1("BuyArmSucceed", boughtArmId);
                    }
                }
                GameShopingPanelCtrl shop = UnityEngine.Object.FindObjectOfType(typeof(GameShopingPanelCtrl)) as GameShopingPanelCtrl;
                if (shop != null)
                {
                    shop.UpdateArmListShow();
                    shop.UpdateShopListStatus();
                    BattleActor owner = BattleUitls.GetOwnerControlledActor();
                    if (owner != null && owner.actorInfo != null && shop.moneyText != null)
                    {
                        shop.moneyText.text = owner.actorInfo.Money.ToString();
                    }
                    if (!isAttrBuy)
                    {
                        LanHooks.ClearShopSelectionAndDetail(shop);
                    }
                }
            }
            catch
            {
            }
        }
```

---

## 六、`/tmp/gemini_shop_free_buy` 隔离原型编译与 5 道静态门禁实测记录

在 `/tmp/gemini_shop_free_buy` 独立目录中基于 `game-adventure-v55-merged-a16.apk` + `qmcs.hd.HDScenes.unity3d` 合入上述三处改动后完整跑通：

1. **`WemobaPatcher.exe` 编译（`-warnaserror`）**：`0 errors, 0 warnings`。
2. **`WemobaPatcher.exe --prepare` + `WemobaLanRuntime.dll` 编译（`mcs -nostdlib -sdk:2 -target:library -optimize+ -warnaserror`）**：`0 errors, 0 warnings`，产物 `WemobaLanRuntime.dll`（128 KB）。
3. **Gate 1a（`--verify-notserialized` 预制体序列化安全）**：`Verified IsNotSerialized safety on all 739 promoted non-SerializeField instance fields (and preserved [SerializeField] fields).`
4. **Gate 1b（`monodis --assemblyref` 纯净 Unity 2.0.5.0 引用校验）**：`WemobaLanRuntime.dll` 仅引用 `mscorlib 2.0.5.0`、`System 2.0.5.0`、`UnityEngine 0.0.0.0`、`Assembly-CSharp 0.0.0.0`、`Assembly-CSharp-firstpass 0.0.0.0`（`0` 处 `Version=4.x`，`0` 处 `System.Core`）。
5. **Gate 1c（`monodis --methodspec` 跨模块泛型零容忍校验）**：`WemobaLanRuntime.dll` MethodSpec 条目数 = `0`；`Assembly-CSharp.dll` 指向 `WemobaLan` 的跨模块 MethodSpec 条目数 = `0`。
6. **Gate 2（双 DLL 全量 `monodis` 反汇编校验）**：
   - `WemobaLanRuntime.dll` 全量反汇编 `29,795` 行 IL，`stderr = 0 bytes`，`BROKEN = 0`；
   - `Assembly-CSharp.dll` 全量反汇编 `1,773,535` 行 IL，`stderr = 0 bytes`，`BROKEN = 0`，`GodxLocalSkin` 内 `Debug::Log` 调用数 = `0`。
7. **Gate 3（`OnGUI(` 零残留校验） & 临时目录清理**：`runtime/*.cs` 中 `OnGUI(` = `0`；验证通过后已执行 `rm -rf /tmp/gemini_shop_free_buy` 并确认 `/tmp/gemini_shop_free_buy` 已彻底移除。
