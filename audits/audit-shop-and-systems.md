# 购买系统 (`WemobaLocalShop`) 与外围系统 (`WemobaLocalSystems`) 纯净 V54 深度 Bug 审查报告

> 审计范围：`wemoba-lan/hd-map/local_shop/WemobaLocalShop.cs`、`INTEGRATION.md`、`wemoba-lan/hd-map/local_systems/WemobaLocalSystems.cs`、`INTEGRATION.md`。  
> 对照基线：`game-adventure-v54-android15.apk` 内 `assets/bin/Data/Managed/`（`Assembly-CSharp.dll` 与 `Assembly-CSharp-firstpass.dll` 反编译 IL，**严格只读，未修改任何源码或 APK**）。

---

## 一、纯净 V54 兼容性结论

- **`System.Core.dll` 存在性**：已核验 `game-adventure-v54-android15.apk` 的 `assets/bin/Data/Managed/` 包含完整 12 个 DLL：  
  `Assembly-CSharp-firstpass.dll`、`Assembly-CSharp.dll`、`Assembly-UnityScript.dll`、`Boo.Lang.dll`、`IBugly.dll`、`Mono.Security.dll`、`System.Core.dll`、`System.Xml.dll`、`System.dll`、`UnityEngine.UI.dll`、`UnityEngine.dll`、`mscorlib.dll`。  
  因此 `WemobaLocalShop.cs` 中使用的 `HashSet<int>` **不会**因缺少 `System.Core.dll` 触发 `TypeLoadException`。
- **独有类引用**：两份源码均**未**引用 `base.apk.1` 独有类（如 `GodxLocalSkin` / `GodxLocalProfile`）。
- **钩子目标方法存在性**：两份 `INTEGRATION.md` 列出的 36 个目标方法在纯净 V54 `Assembly-CSharp.dll` 中 **100% 存在**，参数个数、`static/instance` 属性与文档完全一致；`Growth35::Build(int)` (`L1749851`)、`BagCache::UpdateWareCache(int, WareOneCS)` (`L589229`)、`BagCache::GetBagWareOneCS(uint)` (`L590438`) 均已实证存在。
- **序列化基类核验**：两份 `INTEGRATION.md` 要求提权的 21 个类型中，绝大多数继承自 `System.Object`；仅 **`BuyGoldCtrl`** (`L608748`)、**`ChestPanelCtrl`** (`L754417`)、**`MoneyBarCtrl`** (`L818000`) 继承自 `BaseUI`（`MonoBehaviour` 子类），必须确保 `WemobaPatcher.cs` 在提权时对非 `[SerializeField]` 实例字段保留 `IsNotSerialized = true`。

---

## 二、P0（必崩溃 / 必失效 / 核心功能完全不工作）

### P0-1：`UIEvent_BagItemUpdate_MoneyChanged` 事件签名不匹配（货币栏永不刷新）
- **位置**：
  - `WemobaLocalShop.cs:238, 257, 498, 691`
  - `WemobaLocalSystems.cs:96`
- **V54 实证**：`Assembly-CSharp.il` `L589875` / `L689283` 显示真实签名为：  
  `Messenger.Broadcast<MOBAProtocol.MoneyChangedCS>("UIEvent_BagItemUpdate_MoneyChanged", payload)`（1 参泛型，非 0 参）。
- **根因**：两份代码均调用 0 参 `Messenger.Broadcast("UIEvent_BagItemUpdate_MoneyChanged")`。Unity `Messenger` 中该事件名绑定的是 `Callback<MoneyChangedCS>`，0 参广播会静默失败或抛出 `BroadcastException`，导致买东西/点金/领邮件后顶部货币栏不刷新。
- **最小修复**：统一封装辅助方法，构造 `new MoneyChangedCS()` 后走反射版 `LocalShopState.BroadcastTyped("UIEvent_BagItemUpdate_MoneyChanged", new MoneyChangedCS())`。

### P0-2：`UIEvent_BagItemUpdate_ItemChanged` 事件签名不匹配（背包道具永不刷新）
- **位置**：
  - `WemobaLocalShop.cs:310, 499, 700`
  - `WemobaLocalSystems.cs:136, 155`
- **V54 实证**：`Assembly-CSharp.il` `L590043` / `L595089` 显示真实签名为：  
  `Messenger.Broadcast<MOBAProtocol.WareChangedCS>("UIEvent_BagItemUpdate_ItemChanged", payload)`（1 参泛型，非 0 参）。
- **根因**：同上，0 参广播与监听委托签名不匹配，导致买道具、合成、抽奖后背包数量不刷新。
- **最小修复**：构造 `new WareChangedCS()` 后通过反射 `BroadcastTyped("UIEvent_BagItemUpdate_ItemChanged", new WareChangedCS())` 广播。

### P0-3：`Event_GetChestInfoComplete` 广播参数类型错误（宝箱界面打不开/卡死）
- **位置**：`WemobaLocalShop.cs:578`
- **V54 实证**：`Assembly-CSharp.il` `L753191` / `L753289` 显示真实签名为：  
  `Messenger.Broadcast<MOBAProtocol.NEW_AWARD_BOX_TYPE>("Event_GetChestInfoComplete", type)`。
- **根因**：代码传入了 `CSGetAwardBoxWareListRes info` 而不是枚举 `NEW_AWARD_BOX_TYPE type`，类型不匹配导致宝箱信息回调永不触发。
- **最小修复**：
  ```csharp
  LocalShopState.BroadcastTyped("Event_GetChestInfoComplete", type);
  ```

### P0-4：`Event_ExgCreditAwards` 广播参数类型错误（奖池刷新 UI 不响应）
- **位置**：`WemobaLocalShop.cs:643`
- **V54 实证**：`Assembly-CSharp.il` `L753546` / `L754507` 显示真实签名为：  
  `Messenger.Broadcast<MOBAProtocol.CSExchangeScoreAwardBoxRes>("Event_ExgCreditAwards", res)`。
- **根因**：代码传入了 `CSGetAwardBoxWareListRes refreshed` 而不是 `CSExchangeScoreAwardBoxRes`，监听方签名不匹配。
- **最小修复**：构造 `new CSExchangeScoreAwardBoxRes()`（并按实际字段填充）后广播 `CSExchangeScoreAwardBoxRes`。

### P0-5：`SkinShopMgr` 不存在静态 `Instance` 属性（皮肤商店列表永远为空）
- **位置**：`WemobaLocalShop.cs:531`
- **V54 实证**：`SkinShopMgr` (`L984534–L984620`) 只有实例字段 `SkinShopList`，**没有** `public static SkinShopMgr Instance` 属性或字段。
- **根因**：`typeof(SkinShopMgr).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)` 恒返回 `null`，`listField.SetValue` 永远不会执行，皮肤商店打开后列表为空。
- **最小修复**：将 `WemobaPatcher.cs` 钩子改为直接传入 `SkinShopMgr` 实例（`this` / `ldarg.0`），或通过 `SkinShopMgr` 的持有者（如 `CoreEntry` / `ShopCache`）获取实例后直接写入 `SkinShopList`。

### P0-6：`WemobaLocalSystems.cs` 违反零跨模块泛型 `MethodSpec` 铁律
- **位置**：`WemobaLocalSystems.cs` 多处直接调用 `Messenger.Broadcast<T>(...)`（共 12 处）：
  - `CSGetSignInDataRes` (`L235`)、`CSDailySignInRes` (`L267`)、`CSGetSignInRewardRes` (`L297, L325`)、`CSGetNewSignInRewardRes` (`L354`)
  - `int, ROLE_MAIL_TYPE` (`L517`)、`bool, ROLE_MAIL_TYPE, bool` (`L543`)
  - `CSHeroStarUpRes` (`L659`)、`FightingUpType, int` (`L660, L683, L709, L735, L760`)、`CSHeroColorUpRes` (`L682`)、`CSHeroUseWareRes` (`L708`)
  - `CSArmSubMsgID, int, int` (`L731, L783, L817`)、`CSArmSubMsgID, int` (`L756`)
- **根因**：与 `WemobaLocalShop.cs` 专门使用反射 `BroadcastTyped` 不同，`WemobaLocalSystems.cs` 直接生成跨程序集泛型 `MethodSpec`，在 Unity 4.7 / Mono 2.0 环境及 `Mono.Cecil` 重打包时有极高概率触发 `MissingMethodException` 或 AOT/验证错误。
- **最小修复**：复用或复制 `LocalShopState.BroadcastTyped` 的多参反射辅助（支持 1/2/3 参数的 `MakeGenericMethod`），彻底消除跨程序集泛型 `MethodSpec`。

### P0-7：战绩列表 `CopyPvpBattleStatisticOne` 空指针必崩（有 >=1 条战绩打开即闪退）
- **位置**：`WemobaLocalSystems.cs:698–705`
- **V54 实证**：`PVPMatchRecordData::Init(CSGetPvpResultRecordRes)` (`L884963`) 调用 `Insert(astRecord[i])` → `CopyPvpBattleStatisticOne` (`L884997–L885055`)，`IL_002a–IL_003b` **无判空直接解引用**：
  ```il
  ldarg.1
  ldfld PvpBattleStatistic PvpBattleStatisticOneCS::stBattleStatistic
  ldfld int32 PvpBattleStatistic::iWinCamp
  ```
- **根因**：`OnSendGetRecordData` 构造 `PvpBattleStatisticOneCS` 时未 `new PvpBattleStatistic()`，导致 `stBattleStatistic == null`。只要本地存在至少 1 条记录，打开历史战绩界面必然抛出 `NullReferenceException`。
- **最小修复**：
  ```csharp
  one.stBattleStatistic = new PvpBattleStatistic();
  // 同时确保 stPersonalRankHeroInfo / stPersonalRankBigInfo / astHeroPerformance 不为 null
  res.astHeroPerformance = new PVPHeroPerformanceOne[0];
  res.stPersonalRankHeroInfo = new CSHeroPerformanceInfo();
  res.stPersonalRankBigInfo = new CSHeroPerformanceInfo();
  ```

---

## 三、P1（存档不同步 / 边界隐患 / 局部空指针）

### P1-1：`WemobaLocalSystems.GrantCurrency` 与 `LocalShopState` 货币持久化严重冲突
- **位置**：`WemobaLocalSystems.cs:76–101` vs `WemobaLocalShop.cs:143–157, 179–260`
- **根因**：`WemobaLocalSystems` 签到/邮箱奖励直接加在 `BagCache.BagData.ullMoney` / `ullDiamond` 上，**没有**同步更新 `LocalShopState.Money` / `Diamond` 也没有调用 `LocalShopState.Save()`。下次 `WemobaLocalShop` 调用 `ApplyToBagData()` 或重启读取 `wemoba_local_shop.dat` 时，所有签到与邮件奖励会被**静默覆盖清零**。
- **最小修复**：`WemobaLocalSystems.GrantCurrency` 改为直接调用 `LocalShopState.AddCurrency(1, addGold)` / `LocalShopState.AddCurrency(2, addDiamond)`，确保单一真相源。

### P1-2：`LocalShopState.AddWare` 与 `WemobaLocalSystems.GrantOrUpdateWare` 双轨维护 `BagCS`
- **位置**：`WemobaLocalShop.cs:286–310` vs `WemobaLocalSystems.cs:103–161`
- **根因**：`WemobaLocalShop.AddWare` 更新 `WareDeltas` 并调用 `BagCache.UpdateWareCache(0, updated)`（硬编码索引 `0`！可能覆盖背包第 0 格的其他道具！）；`WemobaLocalSystems.GrantOrUpdateWare` 直接扩容 `bag.astWareList` 但不写 `WareDeltas`。两套逻辑并存会导致重启后道具数量回滚或背包第 0 格被误覆盖。
- **最小修复**：`WemobaLocalShop.AddWare` 中改用 `BagCache.GetWareCacheIndex(wareId)`（`L589267`）定位真实索引，若为 `-1` 再追加到 `astWareList`；并由 `WemobaLocalSystems.GrantOrUpdateWare` 统一转发至 `LocalShopState.AddWare`。

### P1-3：`ShopMallOneCS.astAwards` 与 `CSDailySignInRes.stReward.stData` 未初始化
- **位置**：
  - `WemobaLocalShop.cs:486–496`（`InterceptMallBuyWareItemReq`）
  - `WemobaLocalSystems.cs:256`（`OnSendSignInReq`）
- **风险**：如果 UI 监听方遍历 `res.stShopMallOne.astAwards` 或读取 `res.stReward.stData`，可能触发 `NullReferenceException`。
- **最小修复**：初始化 `res.stShopMallOne.astAwards = new DropDataOne[0];` 和 `res.stReward.stData = new DropDataUnion();`。

### P1-4：`ApplyGrowthDeltaToHero` 与 `Growth35::Build` 钩子顺序
- **位置**：`WemobaLocalSystems.cs:496–533` 及 `INTEGRATION.md` 第 4 节
- **风险**：`HeroCache::GetHeroSeverDataByID` 被高频调用，如果在 `Growth35::Build` **和** `GetHeroSeverDataByID` 两处同时挂钩，虽因 `>` 比较幂等不会无限递增，但会在每次查询时反复调用 `PlayerPrefs.GetString` + `Split('|')` 造成主线程卡顿（GC 抖动）。
- **最小修复**：仅在 `Growth35::Build` 返回前叠加一次，或在内存字典中缓存已解析的 `(heroId -> delta)`。

---

## 四、P2（优化建议与代码健壮性）

1. **无符号 `ulong` 下溢检查（已核验安全）**：`LocalShopState.TrySpendCurrency`（`WemobaLocalShop.cs:186–234`）在执行 `-=` 前均先判断 `if (balance < amount) return false;`，**不会**发生 `ulong` 下溢回绕成 `18446744073709551615`。建议对 `AddCurrency` 补充 `ulong.MaxValue - balance < amount` 饱和保护，防止极端情况下加法溢出。
2. **宝箱十连抽 `bDrawTimws` / `bDailyDrawTimes` 字段拼写（已核验准确）**：协议原字段确实拼写为 `bDrawTimws`（`CSDrawScoreAwardBoxRes` `L481244`、`CSGetAwardBoxWareListRes` `L482774`），`WemobaLocalShop.cs` 赋值正确；`PlayAnimation` / `DoShowAwards` 只读取 `bWareNum` 与 `astWareList`（`L755565–L755685`），无动画卡死风险。
3. **持久化文件 `wemoba_local_shop.dat` 容错**：`LocalShopState.EnsureLoaded` 有完整 `try/catch` 包裹且首次启动会创建默认文件；建议 `Save()` 使用先写 `.tmp` 再 `File.Replace` / `File.Move` 的原子写入策略，避免游戏强杀导致存档截断损坏。
4. **`WemobaLocalShop.cs` 与 `WemobaLocalSystems.cs` 合并反射工具**：将 `BroadcastTyped` 抽成支持 1/2/3 参数的共享静态方法，供两个模块共同调用。
