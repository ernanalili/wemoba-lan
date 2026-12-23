# 《全民超神》其余外围系统全量只读体检与修复蓝图（other-systems-audit）

> **约束说明**：本文档基于 `game-adventure-v55-merged-a16.apk`（`Assembly-CSharp.dll` 反汇编 IL，下称 `ac.il`，共 1,773,911 行）严格只读体检得出，**未修改任何项目源码**。

## 1. 现有本地离线接管资产盘点

APK 内已有以下 7 个离线接管类，确认了当前“已跑通”与“仍走原服 `SendMsg`”的边界：

| 已有接管类 | `ac.il` 范围 | 外部调用点 | 已接管能力 |
| --- | --- | --- | --- |
| `GodxLocalProfile` | `L1746184–L1747233` | 5 处 | 角色基础信息持久化（`RoleInfoCache::get_playerBase` → `Restore`）、改名（`NameSetMgr::SendChangeNameReq` → `ChangeName`）、头像列表与换头像（`RoleHeadAndBorderMgr::SendGetOwnLogoListReq/SendChangeLogoReq` → `FillHeads/ChangeLogo`）、自身名片（`OtherPlayersInfoMgr::GetPlayerRoleInfoByRoleID` → `SelfRole`） |
| `GodxModesLocal` | `L1753072–L1757097` | 35 方法 | 闯关/挑战/竞技场本地流程、阵容过滤（`FilterRoster`）、离线竞技场防守队伍保存（`SaveArenaTeam`） |
| `GodxLeaderboards` | `L1757099–L1761343` | 16 处 | `RankMainUICtrl`、`RankDataCache`、`RankUICtrl`、`MyRankUICtrl`、`GildRankUICtrl`、`OffLineArenaMaxRankPage`、`OffLineArenaRangeRank` 全套本地排行榜与周结算 |
| `GodxWorldChatLocal` | `L1747235–L1750799` | 8 方法 | 本地世界聊天频道模拟（`Tick` / `Emit` / `TryWorldSend`） |
| `Growth35` | `L1764069–L1764590` | 9 处 | 英雄基础数据构建（`HeroCache::GetHeroSeverDataByID` → `Build`）、进面板前 `Prepare`、闯关/竞技场属性应用（`Apply` / `Lineup`） |
| `AdventureStones34` | `L1762751–L1763813` | 22 处 | 闯关宝石背包、页签、镶嵌/卸下/保存/清空、冲突与缺失检测（`HeroPStone*`、`PreciousStoneMgr` 读/装/卸） |
| `VersusStones39` | `L1767811–L1768063` | 6 处 | 对战宝石页读取与属性应用（`ActorInfo`、`HeroData`、`PVPStoneCache::GetSchemeProperty`） |

## 2. 离线网络总闸特征（决定故障形态）

`NetConnectMgr::SendMsg`（`ac.il:L545984–L546002`）实现如下：
- 若 `connect == null`，直接 `return false`（**自身不抛 NRE**）。
- 因此，绝大多数未接管的外围操作在点击后不会因 `SendMsg` 崩溃，而是**静默丢包、无回包回调、UI 无反应、空白列表或停在等待状态**。

## 3. 全量体检总表

| 模块 | 当前状态 | 精确方法签名 / 关键坏点（`ac.il` 行号） | 优先级 | 工作量评估 |
| --- | --- | --- | --- | --- |
| 背包：打开与浏览 | **部分可用** | `BagPanelCtrl`（`L595810`）、`BagConsumeCtrl`、`BagGiftCtrl`、`BagSoulStoneCtrl`、`BagPStoneCtrl`、`BagSkinCtrl` 无直接 `SendMsg`；宝石库存已有 `AdventureStones34::Inventory` 支撑，其余分页依赖 `BagCache` 现有数据 | — | — |
| 背包：出售物品 | **断链（无回包）** | `BagCache::SendSellItem(uint16, TradeCheckOne[])`（`L592871`）、`SellPanel::OnSellClick`（`L603115`）直发 `CSSellWareReq` | **P1** | 低（0.5 天） |
| 背包：使用消耗品/经验卡/礼包 | **断链（无回包）** | `HeroCache::SendHeroUseWare(uint16, WareOneCS, uint16, uint32)`（`L715046`）、`BagItemDetailCtrl::OnSecondClick/OnThirdClick` → `SendUseJumpInfoReq`（`L594057/L594077/L594372`） | **P1** | 中（1 天） |
| 背包：宝石合成/开槽 | **部分断链** | 镶嵌/卸下/切页已由 `AdventureStones34` 接管；但 `PreciousStoneMgr::SendPStoneComposeReq`（`L934280`）、`SendComposeFullReq`（`L934390`）、`SendWareComposeReq`（`L934353`）、`SendUseDiamondToOpen`（`L934495`）、`SendUseWareToOpenSlot`（`L934427`）、`SendSaveStoneScheme`（`L934819`）仍直发 `SendMsg` | **P1** | 中（1 天） |
| 英雄养成：改名 / 换头像 / 基础资料 | **已可用（持久化）** | 已由 `GodxLocalProfile::Restore/ChangeName/FillHeads/ChangeLogo/SelfRole` 完整接管（5 处外部调用点） | — | — |
| 英雄养成：升级 / 初始属性 / 闯关+竞技场套用 | **部分可用** | `Growth35::Build/Prepare/Apply/Lineup` 已接管基础构建与战内应用；但界面上的消耗品升级仍调 `HeroCache::SendHeroUseWare`（`L715046`） | **P1** | 中（见下） |
| 英雄养成：灵魂石合成 / 升星 / 升阶 | **断链（无回包）** | `HeroCache::SendComposeHero`（`L714621`）、`HeroCache::SendHeroStarUp`（`L714670`，由 `HeroStarTipCtrl::SendupStar` `L733615` 调用）、`HeroCache::SendHeroColorUp`（`L714889`） | **P0** | 中（1–1.5 天） |
| 英雄养成：装备强化 / 升星 / 升阶 | **断链（无回包）** | `EquipmentCache::LevelUp`（`L1105915`）、`AverLevelUp`（`L1106040`）、`ColorUp`（`L1105813`）、`StarUp`（`L1105731`）、`DiamondStarUp`（`L1105649`）全部直发 `CSMsgReqBodyUnion(0x67)` | **P0** | 中（1.5 天） |
| 英雄养成：传承 | **断链（无回包）** | `HeroInheritMgr::SendGetAttrInheriPriceReq`（`L709210`）、`SendInheritReq`（`L709250`）、`SendPStoneComposeReq`（`L709290`） | **P2** | 低（0.5 天） |
| 每日签到 | **断链（空白/领不了奖）** | `SignCache::SendGetSignInDataReq`（`L992155`）、`SendSignInReq`（`L991974`）、`SendAccRewardReq`（`L992052`）、`SendSevenReq`（`L992112`）、`SendNewSignReq`（`L991856`）全部直发 `0x5f` | **P0** | 低（0.5 天） |
| 邮箱系统 | **断链（空白/领不了奖）** | `MailBoxDataCache::SendGetMailListReq`（`L808078`）、`SendOpenCurrMailReq`（`L808113`）、`SendGetCurrMailAcceCSReq`（`L808162`，由 `MailBoxContentCtrl::OnConfirm` `L805965` 调用）、`SendFetchAllReq`（`L808197`） | **P0** | 低（0.5 天） |
| 任务 / 活跃 / 成就 | **断链（无回包）** | `TaskCache::SendTaskReq`（`L1004460`，由 `TaskItemCtrl::DoneFuc` `L1007349` 调用）、`SendActivityReq`（`L1004522`）、`SendActivityListReq`（`L1004691`）、`ActiveTaskDataCache::SendActiveTaskReq`（`L1000888`） | **P1** | 中（1 天） |
| 排行榜 | **已可用（本地模拟）** | 已由 `GodxLeaderboards`（16 处外部调用点）接管 `RankMainUICtrl`、`RankDataCache`、`GildRankUICtrl`、`OffLineArena*Rank`；仅剩 `RankDataCache::SendRequestOtherRankReq`（`L944869`）查他人详情走原服 | **P2** | 低（0.25 天） |
| 战绩回放 | **断链（无回包）** | `PVPMatchRecordMgr::SendGetRecordData`（`L886180`）、`SendSaveRecordData`（`L886205`）直发 `CSMsgID = 219`；UI `PVPMatchRecordCtrl` 本身无直发 | **P1** | 低（0.5–1 天） |
| 个人名片 / 头像框 / 隐私开关 | **基本可用（局部断链）** | 自身名片、头像与改名已由 `GodxLocalProfile` 接管；`RoleInfoCache::SendSetSimplePVPHideReq`（`L1096093`）直发 `273` 无回包；`PVPRankBorderpanelCtrl`（`L888283`）无直接 `SendMsg` | **P2** | 低（0.25 天） |
| 商城 / 抽奖 / 章节星级奖励 / 好友 | **断链（无回包）** | `MallMsgProcess::BuyWareItemReq/BuyFightWareReq/OpSaleRandomGiftReq/AwardBoxInfoReq/DrawAwardBoxReq`（`L1717507–L1718355`）、`ShopCache::SendBuyWareReq`（`L980324`）、`ChapterItemCtrl::OnClickReceiveStarReward`（`L835159`）、`FriendDataCache::SendRefuseFriReq`（`L651098`） | **P2** | 中–高（按需逐项） |
| 首页与对战页按钮 / 断线弹窗 | **无 `SendMsg` NRE** | `NetConnectMgr::SendMsg` 在 `connect == null` 时安全返回 `false`；风险在于部分业务在发包后依赖回包解锁状态或提示，或触发 `ReConnectUI`（`L1134234`）/ `ReConnectProcess`（`L566330`） | **P1** | 低（0.5 天） |

## 4. 排名前 5 最高性价比修复技术方案（遵循 Unity 4.7 / Mono 2.0 铁律）

> **实现铁律**：所有注入到 `Assembly-CSharp.dll` 的方法均使用 **public static 非泛型** trampoline（避免 Mono.Cecil 跨模块泛型 `MethodSpec`），不使用 `async/await`、`dynamic` 或新版本 C# 语法；持久化统一走 `PlayerPrefs`（按 `key` 分片存 JSON 或紧凑字符串）。

### Top 1：每日签到闭环（P0，约 0.5 天）
- **拦截点**：`SignCache::SendGetSignInDataReq`（`L992155`）、`SendSignInReq`（`L991974`）、`SendAccRewardReq`（`L992052`）、`SendSevenReq`（`L992112`）。
- **方案**：新增静态类 `LocalSignInService`，以 `PlayerPrefs` 记录 `month`、`signedMask`、`sevenMask`、`accClaimedMask`。调用时直接更新本地掩码并触发原有 UI 刷新回调与 `SignInAwardPanelCtrl::UpdateSignInAward` 展示奖励，同时将金币/钻石/道具写入本地背包或 `GodxLocalProfile`。
- **收益**：极低改动即可跑通每日签到 + 七日礼 + 累签完整闭环，显著提升离线/联机首页完成度。

### Top 2：邮箱系统本地收件箱与一键领取（P0，约 0.5 天）
- **拦截点**：`MailBoxDataCache::SendGetMailListReq`（`L808078`）、`SendOpenCurrMailReq`（`L808113`）、`SendGetCurrMailAcceCSReq`（`L808162`）、`SendFetchAllReq`（`L808197`）。
- **方案**：新增 `LocalMailService`，内置默认欢迎/版本更新奖励邮件，并预留 `PushSystemMail(...)` 供签到/战绩/赛季结算投递。读写状态持久化到 `PlayerPrefs`，点击“阅读/领取/一键领取”立即更新已读/已领状态并弹窗反馈。
- **收益**：消除邮箱空白与领奖无反应问题，还能作为其他本地系统的统一发奖通道。

### Top 3：英雄升星 / 升阶 / 装备强化本地持久化（P0，约 1.5 天）
- **拦截点**：`HeroCache::SendComposeHero`（`L714621`）、`SendHeroStarUp`（`L714670`）、`SendHeroColorUp`（`L714889`）、`EquipmentCache::LevelUp`（`L1105915`）、`AverLevelUp`（`L1106040`）、`ColorUp`（`L1105813`）、`StarUp`（`L1105731`）。
- **方案**：在 `Growth35` 既有的数据模型上叠加一层 `LocalGrowthDelta`（`PlayerPrefs` 存储各英雄的 `level`、`star`、`color` 与 6 件装备的 `lvl/star/color`），拦截上述发包后做本地扣费/扣碎片（或宽松模式跳过）→ 更新增量 → 触发原成功事件并刷新 `HeroUpgradePanelCtrl` / `HeroEquipDetail`。
- **收益**：打通《全民超神》最核心的长线养成反馈，且闯关/竞技场已经通过 `Growth35::Apply` 读取英雄数据，改完即刻在战内生效。

### Top 4：本地战绩记录（`PVPMatchRecordMgr`）（P1，约 0.5 天）
- **拦截点**：`PVPMatchRecordMgr::SendGetRecordData`（`L886180`）、`SendSaveRecordData`（`L886205`）。
- **方案**：新增 `LocalMatchRecordService`，使用环形缓冲（保留最近 20 场）将每场 `Battle` 结算（模式、地图、英雄、皮肤、KDA、胜负、时间戳）序列化存入 `PlayerPrefs`，查询时直接回填 `PVPMatchRecordCtrl` 列表。
- **收益**：离线与联机对战都能留存历史战绩，大幅增强玩家正反馈。

### Top 5：背包出售 / 消耗品使用 / 隐藏战绩开关与离线点击防无响应（P1，约 0.5–1 天）
- **拦截点**：`BagCache::SendSellItem`（`L592871`）、`HeroCache::SendHeroUseWare`（`L715046`）、`RoleInfoCache::SendSetSimplePVPHideReq`（`L1096093`），以及 `NetConnectMgr::SendMsg`（`L545984`）未命中 mock 时返回 `false` 的兜底 Toast 提示。
- **方案**：
  - 出售物品：本地扣数量、加金币，触发 `BagChange` 刷新背包。
  - 使用经验卡/消耗品：本地扣道具、加经验/道具。
  - 隐私开关：本地保存 `bIsHide` 到 `PlayerPrefs`。
  - 未接管按钮兜底：当 `NetConnectMgr::SendMsg` 因 `connect == null` 返回 `false` 且未命中上述本地服务时，节流弹一条简洁 Toast（如“当前离线模式暂不支持该功能”），彻底杜绝“点了没反应”的困惑。
