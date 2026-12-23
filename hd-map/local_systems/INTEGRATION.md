# `WemobaLocalSystems.cs` 1 分钟无痛合入指南

本模块为独立零冲突交付物，包含 4 大外围系统本地持久化闭环（命名空间 `WemobaLan`，严守 Unity 4.7 / Mono 2.0 铁律，所有入口均为 `public static` 非泛型方法）：

- 每日签到 + 七日礼 + 累签（`SignCache`）
- 本地邮箱 + 2 封预置欢迎/福利邮件 + 一键领取（`MailBoxDataCache`）
- 英雄升星 / 升阶 / 吃经验药 + 装备强化持久化（`HeroCache` & `EquipmentCache`）
- 本地 20 场历史战绩环形缓冲（`PVPMatchRecordMgr`）+ 隐私开关（`RoleInfoCache::SendSetSimplePVPHideReq`）

> **防冲突说明**：**未**拦截 `BagCache::SendSellItem` 和 `HeroCache::SendComposeHero`（由 `WemobaLocalShop.cs` 负责）。

---

## 1. 复制文件

将 `WemobaLocalSystems.cs` 复制到 `wemoba-lan/client-patch/runtime/WemobaLocalSystems.cs`，并加入 `build.sh` 编译列表。

## 2. 追加到 `WemobaPatcher.cs` 的 `PromoteVisibility` 类型清单

> **注意**：只提升 `TypeAttributes.Public` / `IsNestedPublic` 及所需成员可见性，**务必保持 `IsNotSerialized = true` 等原有序列化标记不变**。

```csharp
"SignCache",
"MailBoxDataCache",
"MailBoxDataCache/MailBox",
"MailBoxContentShow",
"BagCache",
"Moba.HeroCache",
"EquipmentCache",
"PVPMatchRecordMgr",
"PVPMatchRecordMgr/PVPMatchRecordData",
"RoleInfoCache",
```

## 3. 追加到 `LanHooks.cs` 的非泛型静态跳板签名

```csharp
public static bool OnSendGetSignInDataReq() { return WemobaLocalSystems.OnSendGetSignInDataReq(); }
public static bool OnSendSignInReq(byte bIndex, byte bMonth, byte bIsBackSign, ushort wDiamondNum) { return WemobaLocalSystems.OnSendSignInReq(bIndex, bMonth, bIsBackSign, wDiamondNum); }
public static bool OnSendAccRewardReq(uint dwRewardID) { return WemobaLocalSystems.OnSendAccRewardReq(dwRewardID); }
public static bool OnSendSevenReq(uint dwRewardID) { return WemobaLocalSystems.OnSendSevenReq(dwRewardID); }
public static bool OnSendNewSignReq(int index) { return WemobaLocalSystems.OnSendNewSignReq(index); }

public static bool OnSendGetMailListReq(MOBAProtocol.ROLE_MAIL_TYPE mailType) { return WemobaLocalSystems.OnSendGetMailListReq(mailType); }
public static bool OnSendOpenCurrMailReq(int mailIndex, MOBAProtocol.ROLE_MAIL_TYPE mailType) { return WemobaLocalSystems.OnSendOpenCurrMailReq(mailIndex, mailType); }
public static bool OnSendGetCurrMailAcceCSReq(MailBoxContentShow mail) { return WemobaLocalSystems.OnSendGetCurrMailAcceCSReq(mail); }
public static bool OnSendFetchAllReq(MOBAProtocol.ROLE_MAIL_TYPE mailType) { return WemobaLocalSystems.OnSendFetchAllReq(mailType); }

public static void ApplyGrowthDeltaToHero(MOBAProtocol.HeroDataCS data) { WemobaLocalSystems.ApplyGrowthDeltaToHero(data); }
public static bool OnSendHeroStarUp(ushort wHeroID, ushort wHeroPartNum, ushort wCheckExistHeroPartNum) { return WemobaLocalSystems.OnSendHeroStarUp(wHeroID, wHeroPartNum, wCheckExistHeroPartNum); }
public static bool OnSendHeroColorUp(ushort wHeroID, uint wID, ushort wNum, byte bCheckHeroColor, bool autoBuyWare, uint dwNeedDiamond) { return WemobaLocalSystems.OnSendHeroColorUp(wHeroID, wID, wNum, bCheckHeroColor, autoBuyWare, dwNeedDiamond); }
public static bool OnSendHeroUseWare(ushort wHeroID, MOBAProtocol.WareOneCS stWareInfo, ushort wCheckNum, uint dwNeedMoney) { return WemobaLocalSystems.OnSendHeroUseWare(wHeroID, stWareInfo, wCheckNum, dwNeedMoney); }

public static bool OnEquipLevelUp(int heroID, uint equipID, int wareNum, MOBAProtocol.WareOneCS[] astWareList, uint needMoney) { return WemobaLocalSystems.OnEquipLevelUp(heroID, equipID, wareNum, astWareList, needMoney); }
public static bool OnEquipAverLevelUp(int heroID, System.Collections.Generic.List<MOBAProtocol.WareOneCS> astWareList) { return WemobaLocalSystems.OnEquipAverLevelUp(heroID, astWareList); }
public static bool OnEquipColorUp(int heroID, uint equipID, uint needMoney, bool autoBuyWare, uint needDiamond) { return WemobaLocalSystems.OnEquipColorUp(heroID, equipID, needMoney, autoBuyWare, needDiamond); }
public static bool OnEquipStarUp(int heroID, uint equipID, uint money) { return WemobaLocalSystems.OnEquipStarUp(heroID, equipID, money); }
public static bool OnEquipDiamondStarUp(int heroID, uint equipID, uint needMoney) { return WemobaLocalSystems.OnEquipDiamondStarUp(heroID, equipID, needMoney); }

public static bool OnSendGetRecordData() { return WemobaLocalSystems.OnSendGetRecordData(); }
public static bool OnSendSaveRecordData(int id, bool save) { return WemobaLocalSystems.OnSendSaveRecordData(id, save); }
public static bool OnSendSetSimplePVPHideReq(byte bPvpType, byte bIsHide) { return WemobaLocalSystems.OnSendSetSimplePVPHideReq(bPvpType, bIsHide); }
```

## 4. `WemobaPatcher.cs` 中每处 IL 钩子注入点

所有 `Send*` 拦截均采用**前置拦截模式**：在方法开头依次 `ldarg.*` → `call LanHooks::On*` → `brfalse origStart` → `ret`（`origStart` 指向原方法首条指令）。

| 目标方法 | 前置拦截注入 |
| --- | --- |
| `SignCache::SendGetSignInDataReq()` | `call LanHooks::OnSendGetSignInDataReq(); brfalse orig; ret` |
| `SignCache::SendSignInReq(byte,byte,byte,ushort)` | `ldarg.0..3; call LanHooks::OnSendSignInReq; brfalse orig; ret` |
| `SignCache::SendAccRewardReq(uint)` | `ldarg.0; call LanHooks::OnSendAccRewardReq; brfalse orig; ret` |
| `SignCache::SendSevenReq(uint)` | `ldarg.0; call LanHooks::OnSendSevenReq; brfalse orig; ret` |
| `SignCache::SendNewSignReq(int)` | `ldarg.0; call LanHooks::OnSendNewSignReq; brfalse orig; ret` |
| `MailBoxDataCache::SendGetMailListReq(ROLE_MAIL_TYPE)` | `ldarg.0; call LanHooks::OnSendGetMailListReq; brfalse orig; ret` |
| `MailBoxDataCache::SendOpenCurrMailReq(int,ROLE_MAIL_TYPE)` | `ldarg.0; ldarg.1; call LanHooks::OnSendOpenCurrMailReq; brfalse orig; ret` |
| `MailBoxDataCache::SendGetCurrMailAcceCSReq(MailBoxContentShow)` | `ldarg.0; call LanHooks::OnSendGetCurrMailAcceCSReq; brfalse orig; ret` |
| `MailBoxDataCache::SendFetchAllReq(ROLE_MAIL_TYPE)` | `ldarg.0; call LanHooks::OnSendFetchAllReq; brfalse orig; ret` |
| `Moba.HeroCache::SendHeroStarUp(ushort,ushort,ushort)` | `ldarg.0..2; call LanHooks::OnSendHeroStarUp; brfalse orig; ret` |
| `Moba.HeroCache::SendHeroColorUp(ushort,uint,ushort,byte,bool,uint)` | `ldarg.0..5; call LanHooks::OnSendHeroColorUp; brfalse orig; ret` |
| `Moba.HeroCache::SendHeroUseWare(ushort,WareOneCS,ushort,uint)` | `ldarg.0..3; call LanHooks::OnSendHeroUseWare; brfalse orig; ret` |
| `EquipmentCache::LevelUp(int,uint,int,WareOneCS[],uint)` | `ldarg.0..4; call LanHooks::OnEquipLevelUp; brfalse orig; ret` |
| `EquipmentCache::AverLevelUp(int,List<WareOneCS>)` | `ldarg.0; ldarg.1; call LanHooks::OnEquipAverLevelUp; brfalse orig; ret` |
| `EquipmentCache::ColorUp(int,uint,uint,bool,uint)` | `ldarg.0..4; call LanHooks::OnEquipColorUp; brfalse orig; ret` |
| `EquipmentCache::StarUp(int,uint,uint)` | `ldarg.0..2; call LanHooks::OnEquipStarUp; brfalse orig; ret` |
| `EquipmentCache::DiamondStarUp(int,uint,uint)` | `ldarg.0..2; call LanHooks::OnEquipDiamondStarUp; brfalse orig; ret` |
| `PVPMatchRecordMgr::SendGetRecordData()` | `call LanHooks::OnSendGetRecordData; brfalse orig; ret` |
| `PVPMatchRecordMgr::SendSaveRecordData(int,bool)` | `ldarg.0; ldarg.1; call LanHooks::OnSendSaveRecordData; brfalse orig; ret` |
| `RoleInfoCache::SendSetSimplePVPHideReq(byte,byte)` | `ldarg.0; ldarg.1; call LanHooks::OnSendSetSimplePVPHideReq; brfalse orig; ret` |

**额外 1 处后置叠加钩子**：
- 在 `Growth35::Build(int id)`（或 `Moba.HeroCache::GetHeroSeverDataByID(int id)`）的每条 `ret` 前插入：`dup; call LanHooks::ApplyGrowthDeltaToHero(HeroDataCS)`。
- 在 `LanHooks.OnBattleComplete(Battle battle)` 末尾可选调用 `WemobaLocalSystems.RecordLocalMatch(matchType, mainlandId, score, isWin)` 自动记录每一场完成对局。
