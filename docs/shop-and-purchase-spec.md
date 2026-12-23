# 《全民超神》商店 / 购买 / 皮肤商店 / 宝箱抽奖全链路逆向与本地化修复方案

- **目标包体**：`game-adventure-v55-merged-a16.apk` (`assets/bin/Data/Managed/Assembly-CSharp.dll`，140,853,760 字节)
- **分析方式**：`Mono.Cecil` 0.11.1 静态元数据与 IL 指令逐方法实证（**严格只读，未修改任何项目源码**）
- **改造约束**：遵循 Unity 4.7 / Mono 2.0 铁律 —— 所有 `WemobaLan.LanHooks` 入口方法必须 `public static` 且**零泛型**（Zero Generic `MethodSpec`）；被 `PromoteVisibility` 提升可见性的非 `[SerializeField]` 实例字段必须置 `IsNotSerialized = true`（通过 `WemobaPatcher --verify-notserialized` 校验）。

---

## 0. 已有离线类盘点（已完成 vs 缺失）

| 类名 | 已实现能力（实证） | 缺失 / 与购买系统的关系 |
|---|---|---|
| `GodxLocalProfile` | 昵称、头像、头像框的 `PlayerPrefs` 持久化（`godx.local.profile.*`），恢复 `RoleBaseCS` / `SnsCS` / `CSSimRole` | **不保存**货币（金币/钻石/竞技场币/挑战币/公会币）、背包道具、已购英雄、已购皮肤列表 |
| `GodxLocalSkin` | 注入自定义本地皮肤 `SkinId=65500`（`HeroId=38` 斗战神），覆写 `AddOwnership` / `AddOwnSkin` / `AddSkinDesc` / `Resolve` / `Card` / `View` / `ViewTyped` | 仅硬编码 `65500` 单一皮肤；**不拦截** `SkinShopMgr::SendBuySkin` 与皮肤商店列表回包 |
| `LocalPreferences41` | 英雄宝石页（`SaveHeroPage` / `ReadHeroPage`）与当前穿戴皮肤（`SaveSkin` / `RestoreSkin` / `RetainOrRestoreSkin`）持久化 | 仅保存「当前穿戴的是哪个皮肤」，**未保存**「玩家已购买拥有哪些皮肤」与货币/背包增量 |
| `Growth35` | 离线英雄等级/星级/品阶/装备/宝石/穿戴皮肤构建（`Prepare` / `Build` / `Lineup` / `Apply`） | 无购买、扣费、道具增减逻辑；英雄穿戴皮肤在 `Growth35::Prepare` 时读取 `LocalPreferences41::RetainOrRestoreSkin` |

**核心共用数据结构（本地落盘目标）**：
- `BagCache::get_BagData()` 返回 `MOBAProtocol.BagCS`，货币字段已实证：
  - 金币：`BagCS::ullMoney` (`UInt64`，`BagCache::GetBagJinbiNum()`)
  - 钻石：`BagCS::ullDiamond` (`UInt64`，`BagCache::GetBagDiamondNum()`)
  - PVP 币：`BagCS::ullPvpMoney` (`UInt64`，`BagCache::GetBagPvpMoneyNum()`)
  - 挑战币：`BagCS::ullChallengeMoney` (`UInt64`，`BagCache::GetChallengeMoneyNum()`)
  - 竞技场积分：`BagCS::ullAsyncArenaScore` (`UInt64`，`BagCache::GetJJCScore()`)
  - 公会币：`BagCS::ullLeagueMoney` (`UInt64`，`BagCache::GetGildCoin()`)
- 背包道具：`BagCache::WareInfoCache`、`BagCache::UpdateWareCache(Int32 index, WareOneCS wareOne)`、`BagCache::GetBagWareOneCS(UInt32 wareId)`、`BagCache::GetBagWareNum(UInt32 wareId)`。
- 英雄与皮肤：`HeroCache::get_HeroInfo()` (`HeroCS::astHeroList`)、`HeroCache::GetHeroDataByID(Int32 id, Boolean skipShareHero)`、`MBHeroData::get_heroSeverData()` (`HeroDataCS::SkinList` / `HeroDataCS::dwUsingSkin` / `HeroDataCS::bSkinNum`)。
- 全局 UI 刷新事件：`Messenger::Broadcast("UIEvent_BagItemUpdate_MoneyChanged")`、`Messenger::Broadcast("UIEvent_BagItemUpdate_ItemChanged")`。

---

## 1. 模块一：综合商城（分商城 + 大商城）

### 1.1 当前状态与坏点定位
- **状态**：**未接通（断链）**。
- **分商城（`ShopPanelCtrl` / `ShopItemCtrl` / `ShopBuyTipCtrl` / `ShopSellPanelCtrl` / `ShopCache`）**：
  - 列表来源：打开 `ShopPanelCtrl::OnShow` → `InitPanel()` → `ShopCache::SendShopListReq(Byte bShopID)`，发送 **`CSMsgID = 113`**（`CSRefreshShopListReq`）到官服 `NetConnectMgr::SendMsg`。离线无回包 → `UIEvent_BackShopList_Res` 永不触发 → **列表为空**。
  - 刷新按钮：`ShopPanelCtrl::SendRefresh` / `BtnToEnter` → `ShopCache::SendRefreshShopListReq(Byte bShopID)`，发送 **`CSMsgID = 115`**。
  - 购买按钮：`ShopBuyTipCtrl::BtnToEnter` → `ShopCache::SendBuyWareReq(...)`，发送 **`CSMsgID = 25`**（`CSBuyWareReq`）。离线无 `UIEvent_BuyWare_BackRes` → **点购买无反应**。
  - 出售按钮：`ShopSellPanelCtrl::SendSell` → `BagCache::SendSellItem(UInt16 wSellWareNum, TradeCheckOne[] astSellWareList)`，无本地回包 → **出售卡死**。
- **大商城（`Moba.MallCache` / `Moba.MallMsgProcess` / `ShopHeroCtrl` / `ShopHeroSkinCtrl` / `ShopGemStoneCtrl` / `ShopWareCtrl`）**：
  - 列表来源：`Moba.MallCache::OnMallGoodsRes(CSGetShopMallListRes data)` → `SetShopDataByServerData` → `ShopData::SetShopItemListBy`。
  - 购买按钮：`Moba.MallMsgProcess::BuyWareItemReq(Shop shopType, UInt32 Id, UInt32 buyId, UInt32 wareID, Int32 wareNum, MoneyType moneyType, UInt32 totalPrice)`，同样硬编码 `wShopID = 3` 发送 **`CSMsgID = 25`**。
  - 皮肤/英雄购买入口也会走 `ShopCache::BuyHeroSkin(ShopItemData itemData)`，调用 `MallCache::StartBuyGoods` / `ValidBuyItem` 后发包。

### 1.2 精确类与方法签名
- `ShopCache::SendShopListReq(System.Byte bShopID)` (`CSMsgID = 113`)
- `ShopCache::SendRefreshShopListReq(System.Byte bShopID)` (`CSMsgID = 115`)
- `ShopCache::SendBuyWareReq(System.UInt16 wShopID, System.UInt16 wBuyID, System.UInt32 dwWareID, System.UInt16 wWareNum, System.Byte bCheckMoneyType, System.UInt32 dwCheckMoneyValue, System.Byte bWareType)` (`CSMsgID = 25`)
- `Moba.MallMsgProcess::BuyWareItemReq(MobaResDBMeta.Shop shopType, System.UInt32 Id, System.UInt32 buyId, System.UInt32 wareID, System.Int32 wareNum, MobaResDBMeta.MoneyType moneyType, System.UInt32 totalPrice)` (`CSMsgID = 25`, `wShopID = 3`)
- `BagCache::SendSellItem(System.UInt16 wSellWareNum, MOBAProtocol.TradeCheckOne[] astSellWareList)`
- 回包事件：
  - `UIEvent_BackShopList_Res` (`CSRefreshShopListRes`)
  - `UIEvent_BackRefreshShopList_Res` (`CSRefreshShopListRes`)
  - `UIEvent_BuyWare_BackRes` (`CSBuyWareRes`)
  - `UI_BuyWareItemResponse` (`CSShopMallBuyWareRes`)

### 1.3 最小安全改造方案（`LanHooks` + `WemobaPatcher`）
1. 在 `WemobaLanRuntime` 新增 `LocalShopState` 静态持久化模块（读写 `PlayerPrefs` 或 `Application.persistentDataPath/local_shop.ini`，避免与 `GodxLocalProfile` 冲突），统一管理：
   - 6 类货币余额覆写与扣减/增加（同步写回 `BagCache::get_BagData()` 的 `ullMoney` / `ullDiamond` / `ullPvpMoney` / `ullChallengeMoney` / `ullAsyncArenaScore` / `ullLeagueMoney`）
   - 背包道具增量（更新 `BagCache::WareInfoCache`）
   - 已购皮肤集合 `ownedSkins` 与已购英雄集合 `ownedHeros`
2. `WemobaPatcher` 在以下方法头部插入 `PrependBoolInterceptVoid`（非泛型 `LanHooks`）：
   - `ShopCache::SendShopListReq(byte)` → `LanHooks::InterceptShopListReq(byte shopId)`：
     - **注意**：`shopId == 4` 时同时分流给 `SkinShopMgr`（见模块二）！
     - 其余 `shopId` 直接从本地 `BagCache::WareConfigList` / 配置表构造 `CSRefreshShopListRes`（填充 `bListNum` 与 `astShopList`），调用 `Messenger::Broadcast("UIEvent_BackShopList_Res", res)`。
   - `ShopCache::SendRefreshShopListReq(byte)` → `LanHooks::InterceptShopRefreshReq(byte shopId)`：扣减刷新货币（`ShopCache::GetConsumeMoney`），递增 `ShopCache::refreshCount`，重新随机生成 `CSRefreshShopListRes` 并广播 `UIEvent_BackRefreshShopList_Res`。
   - `ShopCache::SendBuyWareReq(...)` → `LanHooks::InterceptBuyWareReq(...)`：校验并扣减对应货币，发物品/解锁英雄/解锁皮肤并持久化，构造 `CSBuyWareRes`（填回 `stReq.wShopID` / `stReq.wBuyID`），广播 `UIEvent_BuyWare_BackRes` + `UIEvent_BagItemUpdate_MoneyChanged` + `UIEvent_BagItemUpdate_ItemChanged`。
   - `Moba.MallMsgProcess::BuyWareItemReq(...)` → `LanHooks::InterceptMallBuyWareItemReq(...)`：同上逻辑，构造 `CSShopMallBuyWareRes` 并广播 `UI_BuyWareItemResponse`，驱动 `MallCache::OnBuyResponse` 自动更新 `ShopData` 与 `UI_UpdateShopData`。
   - `BagCache::SendSellItem(...)` → `LanHooks::InterceptSellItem(...)`：扣除背包物品、加金币并持久化，刷新 `ShopSellPanelCtrl`。

---

## 2. 模块二：皮肤商店与皮肤穿戴

### 2.1 当前状态与坏点定位
- **状态**：**半通（本地仅 `GodxLocalSkin.SkinId=65500` 硬编码拥有，商店购买/刷新断链）**。
- **实证细节**：
  - 皮肤商店列表：`SkinShopMgr::SendGetSkinShopListReq()` 直接调用 `ShopCache::SendShopListReq(4)`（即 **`wShopID = 4`**）。离线无 `CSGetSkinShopListRes` 回包 → `SkinShopMgr::SkinShopList` 为空，`UI_SkinShopUpdate` 不触发 → **皮肤商店空白**。
  - 皮肤商店购买：`SkinShopItemCtrl::BuySkin` 与 `SkinItemTipsCtrl::BuySkin` 均调用 `SkinShopMgr::SendBuySkin(UInt32 skinID)`，发送 **`CSMsgID = 25`**（`CSBuyWareReq`，`wShopID = 4`, `wBuyID = (ushort)skinID`）。
  - 拥有判定：`HeroSkinMgr::IsPlayerHaveSkin(Int32 skinID)` 检查默认皮肤、`HeroDataCS::SkinList`、`PlayerExCS::stPresellSkin`，末尾调用 `GodxLocalSkin::AddOwnership(Boolean original, Int32 skinId)`（目前仅放行 `65500`）。
  - 穿戴与持久化：`HeroCache::BackUseSkin(CSUseHeroSkinRes)` 设置 `HeroDataCS::dwUsingSkin` 并广播 `Event_CsUseSkin`；`LocalPreferences41::SaveSkin(hero, skin)` 可持久化**穿戴中**皮肤，但**未持久化购买获得的所有权**。

### 2.2 精确类与方法签名
- `SkinShopMgr::SendGetSkinShopListReq()`（内部调 `ShopCache::SendShopListReq(4)`）
- `SkinShopMgr::SendBuySkin(System.UInt32 skinID)` (`CSMsgID = 25`, `wShopID = 4`, `wBuyID = (ushort)skinID`)
- `HeroSkinMgr::IsPlayerHaveSkin(System.Int32 skinID)` -> `System.Boolean`
- `HeroSkinMgr::GetOwnSkinList()` -> `System.Collections.Generic.List<System.Int32>`
- `HeroCache::BackBuySkin(MOBAProtocol.CSBuyHeroSkinRes buyHeroSkinRes)` -> 更新 `HeroDataCS::SkinList` 并广播 `Event_CsBuySkin`
- `HeroCache::BackUseSkin(MOBAProtocol.CSUseHeroSkinRes useHeroSkinRes)` -> 更新 `HeroDataCS::dwUsingSkin` 并广播 `Event_CsUseSkin`

### 2.3 最小安全改造方案
1. **商店列表填充**：在 `LanHooks::InterceptShopListReq(byte shopId)` 中捕获 `shopId == 4`，扫描本地 `GameDataMgr` 的 `HeroSkinDesc` 表，填充 `SkinShopMgr::SkinShopList`（按 `CSSkinShopListOne` 构造 `dwSkinID`、`dwWareID`、`dwWareCount`），广播 `UI_SkinShopUpdate`。
2. **购买拦截与落盘**：在 `SkinShopMgr::SendBuySkin(uint skinID)` 头部挂 `PrependBoolInterceptVoid` → `LanHooks::InterceptBuySkin(uint skinId)`：
   - 扣减货币（或皮肤碎片）
   - 写入 `LocalShopState` 持久化集合 `ownedSkins`
   - 调用 `HeroCache::BackBuySkin`（构造 `chResult = 0` 的 `CSBuyHeroSkinRes`）把皮肤追加到 `HeroDataCS::SkinList`
   - 同步广播 `UIEvent_BuyWare_BackRes`（`wShopID = 4`, `wBuyID = (ushort)skinId`）让 `SkinShopPanelCtrl` 与 `SkinShopItemCtrl` 即刻刷新为「已拥有」。
3. **拥有判定扩容**：在 `GodxLocalSkin::AddOwnership` 或 `HeroSkinMgr::IsPlayerHaveSkin` 后置挂钩 `LanHooks::OrOwnedSkin(bool original, int skinId)`，查询 `LocalShopState.HasOwnedSkin(skinId)`，确保重启后所有已购皮肤永久生效。
4. **穿戴持久化**：在 `HeroCache::BackUseSkin`（及实际发包穿戴入口）调用 `LocalPreferences41::SaveSkin(heroId, skinId)`，重启后由 `Growth35::Prepare` → `LocalPreferences41::RetainOrRestoreSkin` 自动恢复。

---

## 3. 模块三：寻宝 / 宝箱抽奖（`ChestPanelCtrl` / `ChestCache`）

### 3.1 当前状态与坏点定位
- **状态**：**未接通（断链）**。
- **实证协议**：
  - 拉取宝箱商品池与次数：`ChestCache::SendRequestChestInfo(NEW_AWARD_BOX_TYPE type)` → **`CSMsgID = 264`**（`CSGetAwardBoxWareListReq`）。离线无回包 → `boxInfoDic` 为空，界面无商品预览与抽卡按钮价格。
  - 抽奖请求：`ChestPanelCtrl::OnSingleBuyBtn` / `DoRequestLottery` → `ChestCache::ChestLotteryRequest(Byte bDrawType, Byte bMoneyType, UInt32 dwMoneyValue)` → **`CSMsgID = 260`**（`CSDrawScoreAwardBoxReq`）。
  - 刷新奖池：`ChestPanelCtrl::SendRefresh` → `ChestCache::SendRefresh(Byte bDrawType)` → **`CSMsgID = 266`**（`CSExchangeScoreAwardBoxReq`）。
  - **原版动画与结算触发点**（完全本地驱动，无需额外重写动画）：
    - 广播 `Messenger::Broadcast("Event_GetChestAwards", res)`（`res` 为 `CSDrawScoreAwardBoxRes`）
    - `ChestPanelCtrl::OnGetAwards` 自动调用 `PlayAnimation(res)` 协程（`ChestPanelCtrl/<PlayAnimation>c__Iterator4C`），播完后自动调用 `DoShowAwards(res)` → `AwardPanelMgr::ShowPanel(...)` 弹出原版炫酷结算弹窗！

### 3.2 精确类与方法签名
- `ChestCache::SendRequestChestInfo(MOBAProtocol.NEW_AWARD_BOX_TYPE type)` (`CSMsgID = 264`)
- `ChestCache::ChestLotteryRequest(System.Byte bDrawType, System.Byte bMoneyType, System.UInt32 dwMoneyValue)` (`CSMsgID = 260`)
- `ChestCache::SendRefresh(System.Byte bDrawType)` (`CSMsgID = 266`)
- `ChestPanelCtrl::OnGetAwards(MOBAProtocol.CSDrawScoreAwardBoxRes res)`
- `ChestPanelCtrl::DoShowAwards(MOBAProtocol.CSDrawScoreAwardBoxRes res)`

### 3.3 最小安全改造方案
1. 在 `ChestCache::SendRequestChestInfo` 挂 `PrependBoolInterceptVoid` → `LanHooks::InterceptRequestChestInfo(int boxType)`：
   - 若 `ChestCache::boxInfoDic` 无数据，从本地配置表（英雄/皮肤/装备/宝石/灵魂石池）构造 `CSGetAwardBoxWareListRes`（含 `astWareList`、`bWareNum`、`bMoneyType`、`dwMoneyValue`、`bDailyDrawTimes`、`iNeedResetDiamond`），写入 `boxInfoDic`，广播 `Event_GetChestInfoComplete`。
2. 在 `ChestCache::ChestLotteryRequest` 挂 `PrependBoolInterceptVoid` → `LanHooks::InterceptChestLottery(byte drawType, byte moneyType, uint moneyValue)`：
   - 扣减 `moneyValue`（若当日免费次数未用完则免扣），更新本地持久化计数。
   - 按权重随机生成掉落 `DropDataOne[] astWareList`（兼容单抽/十连，将奖励真实写入 `BagCache` / `HeroCache` / `LocalShopState`）。
   - 构造 `CSDrawScoreAwardBoxRes`（`dwResult = 0`, `bDrawType`, `bMoneyType`, `dwMoneyValue`, `bWareNum`, `astWareList`, `bDrawTimws`, `bDailyDrawTimes`）。
   - 广播 `Messenger::Broadcast("Event_GetChestAwards", res)` → **直接复用原版 `PlayAnimation` 动画与 `AwardPanelMgr::ShowPanel` 结算界面**！
3. 在 `ChestCache::SendRefresh` 挂 `PrependBoolInterceptVoid` → `LanHooks::InterceptChestRefresh(byte drawType)`：扣钻并重置本地 `boxInfoDic` 奖池后广播 `Event_ExgCreditAwards`。

---

## 4. 模块四：顶部快捷加号购买（金币 `+` / 钻石 `+` / 体力 `+`）

### 4.1 当前状态与坏点定位
- **状态**：**未接通（点击弹停服充值页或发包卡死）**。
- **实证回调映射**（`MoneyBarCtrl`）：
  1. **金币 `+`** → `MoneyBarCtrl::OpenBuyGoldPanel(GameObject btn)`：检查 `IDIPCache::GetSystemOpenInfo(SystemType=11)` 后打开 `BuyGoldCtrl`（渠道 42）。点击兑换最终调用 `Moba.BuyGoldCtrl::SendDianJinReq(UInt16 wBegCount, UInt16 wEndCount, UInt64 ullConsumeMoney, UInt64 bugMeney, Int32 buyCount)`，发送 **`CSMsgID = 111`**（`CSDianJinReq`）。且发包后把按钮置灰（`PauseEffect::MakeGray` + `CanBuy = false`），无回包会**永久灰死**。
  2. **钻石 `+`** → `MoneyBarCtrl::OpenBuyDiamondPanel(GameObject btn)`：打开停服的 `VIPRechargeCtrl`（渠道 38，走米大师 `MidasPayInfo`）。
  3. **其他货币/体力 `+`** → `MoneyBarCtrl::OpenBuyOtherPanel(GameObject btn)` 转发到 `OpenBuyDiamondPanel`；而体力购买弹窗 `BuyEnergyTips::OnBuy`（及 `ChallengePanelCtrl::ConfirmBuyEnergy`、`SectionInfoCtrl::ConfirmBuyEnergy`）均调用 **`BuyMgr::SendBuyEnergyTimesReq()`**，发送 **`CSMsgID = 127`**（`CSBuyEnergyReq`）。

### 4.2 最小安全改造方案
1. **点金（金币 `+`）**：在 `Moba.BuyGoldCtrl::SendDianJinReq` 挂 `PrependBoolInterceptVoid` → `LanHooks::InterceptDianJinReq(...)`：
   - 扣减 `ullConsumeMoney` 钻石、增加对应金币 `bugMeney`（或按 `DianJinOutputDesc` 计算）、更新 `PlayerExCS::stDianJinInfo.dwOpCount` 并持久化。
   - 构造 `CSDianJinRes` 调用 `ResponseDianJinRes`，同时恢复 `CanBuy = true` 与取消置灰，广播 `UIEvent_BagItemUpdate_MoneyChanged`。
2. **钻石 `+`**：在 `MoneyBarCtrl::OpenBuyDiamondPanel` 挂 `PrependBoolInterceptVoid` → `LanHooks::InterceptOpenBuyDiamond()`：
   - 不跳转已停服的 `VIPRechargeCtrl`，而是弹出原生 `MessageBox::Show` 确认框（如「免费补充 10,000 钻石？」），确认后直接给 `BagCS::ullDiamond += 10000` 并落盘，广播 `UIEvent_BagItemUpdate_MoneyChanged`。
3. **体力 `+`**：在 `BuyMgr::SendBuyEnergyTimesReq` 挂 `PrependBoolInterceptVoid` → `LanHooks::InterceptBuyEnergyReq()`：
   - 扣减少量钻石（或免费）、增加体力 `dwEnergy`（更新角色体力与 `PlayerExCS::wBuyEnergyCount`）并持久化，同步触发体力 UI 刷新，彻底消除 `ChallengePanelCtrl` / `SectionInfoCtrl` / `BuyEnergyTips` 三处体力购买卡死。

---

## 5. 模块五：英雄页 / 宝石页直接购买

### 5.1 当前状态与坏点定位
- **状态**：**未接通（与模块一共享 `CSMsgID = 25` 或独立英雄协议）**。
- **实证入口**：
  - 大商城英雄页（`ShopHeroCtrl`）、皮肤页（`ShopHeroSkinCtrl`）、宝石页（`ShopGemStoneCtrl`）、道具页（`ShopWareCtrl`）全部依赖 `Moba.MallCache::get_ShopData()`。购买请求统一走 **`Moba.MallMsgProcess::BuyWareItemReq`**（`CSMsgID = 25`, `wShopID = 3`）或 **`ShopCache::BuyHeroSkin(ShopItemData)`**。
  - 英雄详情页碎片合成/升星/升阶直接发包：`HeroCache::SendComposeHero`、`HeroCache::SendHeroStarUp`、`HeroCache::SendHeroColorUp`、`HeroCache::SendHeroUseWare`。

### 5.2 最小安全改造方案
1. **复用模块一统一拦截**：接管 `Moba.MallMsgProcess::BuyWareItemReq` 与 `ShopCache::SendBuyWareReq` 后，大商城英雄/皮肤/宝石/道具页的购买自动打通；在 `LocalShopState` 中区分 `AwardType`（英雄 → 解锁并写入 `HeroCS::astHeroList`；皮肤 → 写入 `ownedSkins` + `HeroDataCS::SkinList`；宝石/道具 → 写入 `BagCache::WareInfoCache`）。
2. **补充英雄直购与合成兜底**（按需）：如需支持未拥有英雄的碎片合成，在 `HeroCache::SendComposeHero` 挂载 `LanHooks::InterceptComposeHero` 扣减碎片并解锁英雄，写入 `LocalShopState` 并广播英雄列表刷新事件。

---

## 6. 建议补丁挂载清单总览（`WemobaPatcher` + `LanHooks`）

| 序号 | 目标方法（`Assembly-CSharp.dll`） | `CSMsgID` | 对应 `LanHooks`（非泛型 `public static bool`） | 所属模块 |
|---|---|---|---|---|
| 1 | `ShopCache::SendShopListReq(byte)` | 113 | `InterceptShopListReq(byte)` | 模块一 & 二 |
| 2 | `ShopCache::SendRefreshShopListReq(byte)` | 115 | `InterceptShopRefreshReq(byte)` | 模块一 |
| 3 | `ShopCache::SendBuyWareReq(...)` | 25 | `InterceptBuyWareReq(...)` | 模块一 |
| 4 | `Moba.MallMsgProcess::BuyWareItemReq(...)` | 25 | `InterceptMallBuyWareItemReq(...)` | 模块一 & 五 |
| 5 | `BagCache::SendSellItem(...)` | - | `InterceptSellItem(...)` | 模块一 |
| 6 | `SkinShopMgr::SendBuySkin(uint)` | 25 | `InterceptBuySkin(uint)` | 模块二 |
| 7 | `HeroSkinMgr::IsPlayerHaveSkin(int)`（尾部/覆写） | - | `OrOwnedSkin(bool, int)` | 模块二 |
| 8 | `ChestCache::SendRequestChestInfo(NEW_AWARD_BOX_TYPE)` | 264 | `InterceptRequestChestInfo(int)` | 模块三 |
| 9 | `ChestCache::ChestLotteryRequest(byte, byte, uint)` | 260 | `InterceptChestLottery(byte, byte, uint)` | 模块三 |
| 10 | `ChestCache::SendRefresh(byte)` | 266 | `InterceptChestRefresh(byte)` | 模块三 |
| 11 | `Moba.BuyGoldCtrl::SendDianJinReq(...)` | 111 | `InterceptDianJinReq(...)` | 模块四 |
| 12 | `MoneyBarCtrl::OpenBuyDiamondPanel(GameObject)` | - | `InterceptOpenBuyDiamond()` | 模块四 |
| 13 | `BuyMgr::SendBuyEnergyTimesReq()` | 127 | `InterceptBuyEnergyReq()` | 模块四 |

### 实现校验铁律
1. 新增 `PromoteVisibility` 类型（如 `ShopCache`、`SkinShopMgr`、`ChestCache`、`ChestPanelCtrl`、`Moba.BuyGoldCtrl`、`BuyMgr`、`BagCache`、`Moba.HeroCache`、`Moba.MallCache`）时，**必须**同步执行 `WemobaPatcher.exe --verify-notserialized`，确保所有非 `[SerializeField]` 提权实例字段均标记 `IsNotSerialized = true`。
2. 所有 `LanHooks` 方法禁止出现泛型参数与跨程序集 `MethodSpec`，确保 Unity 4.7 Mono 2.0 零崩溃。
3. 持久化文件统一使用 `Application.persistentDataPath` 独立键/文件，在每次货币变动、道具增减、英雄/皮肤解锁后立即落盘。
