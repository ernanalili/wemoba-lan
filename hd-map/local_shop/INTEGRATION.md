# `WemobaLocalShop.cs` 1 分钟合入指南

本模块为 100% 独立、零第三方依赖、Unity 4.7 / Mono 2.0 兼容的本地购买系统实现，可直接复制进 `wemoba-lan/client-patch/runtime/` 随 `WemobaLanRuntime.dll` 一并编译。

## 1. 文件合入
```bash
cp wemoba-lan/hd-map/local_shop/WemobaLocalShop.cs wemoba-lan/client-patch/runtime/WemobaLocalShop.cs
```
`build.sh` 已通过 `"${SCRIPT_DIR}"/runtime/*.cs` 自动编译，无需修改编译命令。

## 2. `WemobaPatcher.cs` -> `PromoteVisibility` 追加类型清单
在 `fullTypePromotions` 数组中追加以下类型（确保 `MakeTypeAndMembersPublic` 对所有非 `[SerializeField]` 实例字段自动标记 `IsNotSerialized = true`，并通过 `--verify-notserialized` 校验）：

```csharp
"BagCache",
"ShopCache",
"SkinShopMgr",
"ChestCache",
"ChestPanelCtrl",
"Moba.BuyGoldCtrl",
"BuyMgr",
"MoneyBarCtrl",
"Moba.HeroCache",
"Moba.MallCache",
"Moba.MallMsgProcess",
"HeroSkinMgr",
"LocalPreferences41",
"Messenger",
"TipsMgr",
```

## 3. `LanHooks.cs` 非泛型静态跳板签名
所有方法必须 `public static` 且**零泛型**（避免跨程序集 `MethodSpec`）：

```csharp
public static bool InterceptShopListReq(byte shopId) => WemobaLocalShop.InterceptShopListReq(shopId);
public static bool InterceptShopRefreshReq(byte shopId) => WemobaLocalShop.InterceptShopRefreshReq(shopId);
public static bool InterceptBuyWareReq(ushort wShopID, ushort wBuyID, uint dwWareID, ushort wWareNum, byte bCheckMoneyType, uint dwCheckMoneyValue, byte bWareType)
    => WemobaLocalShop.InterceptBuyWareReq(wShopID, wBuyID, dwWareID, wWareNum, bCheckMoneyType, dwCheckMoneyValue, bWareType);
public static bool InterceptMallBuyWareItemReq(int shopType, uint id, uint buyId, uint wareId, int wareNum, int moneyType, uint totalPrice)
    => WemobaLocalShop.InterceptMallBuyWareItemReq(shopType, id, buyId, wareId, wareNum, moneyType, totalPrice);
public static bool InterceptSellItem(ushort wSellWareNum, MOBAProtocol.TradeCheckOne[] astSellWareList)
    => WemobaLocalShop.InterceptSellItem(wSellWareNum, astSellWareList);
public static bool InterceptBuySkin(uint skinId) => WemobaLocalShop.InterceptBuySkin(skinId);
public static bool OrOwnedSkin(bool original, int skinId) => WemobaLocalShop.OrOwnedSkin(original, skinId);
public static bool InterceptRequestChestInfo(int boxType) => WemobaLocalShop.InterceptRequestChestInfo((MOBAProtocol.NEW_AWARD_BOX_TYPE)boxType);
public static bool InterceptChestLottery(byte drawType, byte moneyType, uint moneyValue) => WemobaLocalShop.InterceptChestLottery(drawType, moneyType, moneyValue);
public static bool InterceptChestRefresh(byte drawType) => WemobaLocalShop.InterceptChestRefresh(drawType);
public static bool InterceptDianJinReq(Moba.BuyGoldCtrl ctrl, ushort wBegCount, ushort wEndCount, ulong ullConsumeMoney, ulong bugMeney, int buyCount)
    => WemobaLocalShop.InterceptDianJinReq(ctrl, wBegCount, wEndCount, ullConsumeMoney, bugMeney, buyCount);
public static bool InterceptOpenBuyDiamond() => WemobaLocalShop.InterceptOpenBuyDiamond();
public static bool InterceptBuyEnergyReq() => WemobaLocalShop.InterceptBuyEnergyReq();
public static bool InterceptComposeHero(ushort wGenHeroID, ushort wCheckExistHeroPartNum)
    => WemobaLocalShop.InterceptComposeHero(wGenHeroID, wCheckExistHeroPartNum);
```

## 4. `WemobaPatcher.cs` IL 钩子挂载清单
全部使用现有的 `PrependBoolInterceptVoid`：

| 目标方法 | 传入参数（`Instruction`） | 对应 `LanHooks` 方法 |
| --- | --- | --- |
| `ShopCache::SendShopListReq(byte)` | `Ldarg_0` | `InterceptShopListReq` |
| `ShopCache::SendRefreshShopListReq(byte)` | `Ldarg_0` | `InterceptShopRefreshReq` |
| `ShopCache::SendBuyWareReq(...)` | `Ldarg_0..Ldarg_S 6` | `InterceptBuyWareReq` |
| `Moba.MallMsgProcess::BuyWareItemReq(...)` | `Ldarg_1..Ldarg_S 7` | `InterceptMallBuyWareItemReq` |
| `BagCache::SendSellItem(...)` | `Ldarg_0, Ldarg_1` | `InterceptSellItem` |
| `SkinShopMgr::SendBuySkin(uint)` | `Ldarg_1` | `InterceptBuySkin` |
| `HeroSkinMgr::IsPlayerHaveSkin(int)` | 尾部 `ret` 前 `Ldarg_0`（保留原栈 bool） | `OrOwnedSkin` |
| `ChestCache::SendRequestChestInfo(NEW_AWARD_BOX_TYPE)` | `Ldarg_0` | `InterceptRequestChestInfo` |
| `ChestCache::ChestLotteryRequest(byte, byte, uint)` | `Ldarg_0, Ldarg_1, Ldarg_2` | `InterceptChestLottery` |
| `ChestCache::SendRefresh(byte)` | `Ldarg_0` | `InterceptChestRefresh` |
| `Moba.BuyGoldCtrl::SendDianJinReq(...)` | `Ldarg_0..Ldarg_S 5` | `InterceptDianJinReq` |
| `MoneyBarCtrl::OpenBuyDiamondPanel(GameObject)` | 无 | `InterceptOpenBuyDiamond` |
| `BuyMgr::SendBuyEnergyTimesReq()` | 无 | `InterceptBuyEnergyReq` |
| `Moba.HeroCache::SendComposeHero(ushort, ushort)` | `Ldarg_0, Ldarg_1` | `InterceptComposeHero` |

## 5. 运行时零泛型说明
`LocalShopState.BroadcastTyped` 通过反射调用 `Messenger.Broadcast<T>(string, T)`，因此本模块编译产物中**零跨模块泛型 `MethodSpec`**，完全遵守 Unity 4.7 / Mono 2.0 铁律。
