# `v55-merged` + `wemoba-lan` 联机补丁「英雄数值、宝石数值、双端帧同步一致性与全链路伤害公式」深度只读审计报告

- **审计对象**：
  1. 底包程序集：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk` -> `assets/bin/Data/Managed/Assembly-CSharp.dll`（4,058 个顶层类型，含 `[4040..4057]` 共 18 个 `v55-merged` 注入自定义类）与 `Assembly-CSharp-firstpass.dll`（`MOBAProtocol` / `MobaResDBMeta` 协议与表结构）。
  2. 联机补丁源码：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs` 及 `wemoba-lan/client-patch/runtime/{WemobaLanSession.cs, WemobaLanLockstepDriver.cs, LanHooks.cs, WemobaLanDetRandom.cs, LanProtocol.cs}`。
- **审计性质**：100% 严格只读（零源码改动、零 APK 改动、零 `.bytes`/`sharedassets*` 扫描），所有结论均由 Mono.Cecil IL 指令偏移（`Class::Method @ IL_XXXX`）与 C# `文件:行号` 双向实证支撑。

---

## 一、执行摘要与问题分级总览（Executive Summary）

本次全链路 IL 审计共定位出 **2 项 `P0` 严重数值缺陷**、**2 项 `P1` 重要隐患/功能缺失**、**3 项 `P2` 次要边界/耦合隐患**，并完成了对 **6 大核心子系统完全健康/忠于官方原版** 的字节码级实证。

### 关键结论速览
1. **当前异地联机 5v5/3v3/1v1 是否会因为双端本地宝石页或英雄养成进度不同而帧同步 Desync？**
   - **当前版本不会 Desync，但原因具有「双重巧合掩盖」特征**：
     - 英雄基础属性方面，`WemobaLanSession::HandleMatchInit` 用全新 `HeroDataCS { wID, dwUsingSkin }` 构造 `MBHeroData` 且走 `MobaGameType.gameType = 0`（公平竞技 `PVCMobaBattle`），加上 `H-08` 屏蔽单机敌方难度加成、`H-03` 统一播种 `m_BattleRand`，1~10 号英雄的等级、基础攻防血量与局内升级成长在蓝红双端 **100% 字节级一致**。
     - 宝石方面，`H-09` 强制联机全员 `VersusStones39::SelectPage` 返回 `255`（预设方案），彻底阻断了读取本机 `PlayerPrefs` 6 页宝石；但由于底包 `LoadingArtwork::GemDefaults` 填的是 9 级宝石 ID（`20X9`），被 `VersusStoneLevels40::FindStone`（仅放行 1~5 级 `20X1..20X5`）100% 过滤为空，**联机全场 10 人当前实际均为 0 宝石属性**。
     - **高危预警（`[P1-1]`）**：底包 `HeroData::InitHeroDataStoneAttibute` 与 `ActorInfo::InitHeroDataStoneAttibute` 传给 `PVPStoneCache::GetSchemeProperty` 的英雄 ID 是 `HeroCache` 里的 `heroSeverData.wID`（冷启动未点开英雄列表时 `Growth35.Ready == false`，`wID == 0`！）而非英雄真实 ID。**一旦未来把 `GemDefaults` 修复为 5 级 ID `20X5`，未点开过英雄列表的手机与点开过英雄列表的手机会立刻算出不同职业宝石套并第 1 帧 Desync！** 必须两项同步修复。
2. **单机与离线各模式数值是否正常？**
   - **单机 5v5/3v3/1v1/大乱斗/克隆/无限火力 & 离线排位**：英雄基础数值与成长公式 100% 正常；但受 `[P0-1]` 影响，**全场 9 名 AI 人机均为 0 宝石**，而本地玩家从未手动保存过的宝石页却绕过降级拿到了 **9 级宝石（`20X9`）**，手动编辑保存后又变回 **5 级上限（`20X5`）**。
   - **离线竞技场（`GodxModesLocal`）存在 `[P0-2]` 严重数值退化**：`v55-merged` 启用 `GodxModesLocal` 替换 `LocalArena18` 后，漏调了 `Growth35::Prepare()`、`Growth35::Apply(actor)` 与 `LocalArena18::FullSkills(battle, actor)`，导致离线竞技场双方 6 名英雄**全部退化为 1 级裸装 PVP 白板（约 500~700 血、1 级技能，丢失全部 75 级 5 星金品满装满宝石养成属性）**，且 `ArenaHeroData` 丢弃了 `h.dwUsingSkin` 导致 `WemobaPatcher` Feature C 给防守人机分配的随机皮肤被覆盖失效。
   - **冒险/闯关模式 & 英雄 `#38`（孙悟空）**：75 级满星金品满装 + 6 颗冒险宝石属性计算完全符合官方 `RoleAttributeTable::GetHeroCombatScore` 公式，无翻倍或清零；`#38` 仅在 `GodxLocalSkin` 挂载扩展皮肤 `65500`，零属性改动。
3. **全链路伤害公式与随机数替换是否正常？**
   - `MAMI_Logic.DamageCalculator`（物理/法术百分比+固定双穿、负甲 130% 增伤上限、真实伤害无视双抗、暴击率 70% 硬上限、基础 200% 暴伤、生物限定吸血、护盾抵扣）与 `Attr.CAttr/AttrLimit`（攻速 2.5 上限、常规 CDR 40% 上限、移速 522 上限）**100% 原版字节码未受篡改**，`RandSeq::NextRange` 左闭右开 `[min, max)` 与 `UnityEngine.Random.Range(int,int)` 完全等价，未误伤暴击率分布或防御塔/野怪判定。

### 问题清单汇总表

| 编号 | 级别 | 所属维度 | 问题简述 | 核心定位（IL / 源码） |
| :--- | :---: | :---: | :--- | :--- |
| **P0-1** | **P0** | 维度 1 / 3 | `LoadingArtwork::GemDefaults` 预设 9 级宝石 ID（`20X9`）被 `VersusStoneLevels40::FindStone`（1~5 级锁）全数过滤，导致单机 9 名 AI 与联机 10 名英雄全部 **0 宝石加成**；而单机玩家未改过的默认宝石页绕过降级直接吃 **9 级宝石** | `LoadingArtwork::.cctor @ IL_0045`、`VersusStoneLevels40::FindStone @ IL_0000`、`LoadingArtwork::EnsureGemPages @ IL_0086` |
| **P0-2** | **P0** | 维度 2 | 离线竞技场 `GodxModesLocal` 漏调 `Growth35::Prepare/Apply` 与满级技能初始化，双方 6 英雄退化为 **1 级裸装 PVP 白板 + 1 级技能**；且 `ArenaHeroData` 丢弃 `h.dwUsingSkin` 抹掉防守人机随机皮肤 | `GodxModesLocal::CreateArenaTeam @ IL_03D0`、`GodxModesLocal::ArenaHeroData @ IL_0001`、`WemobaPatcher.cs:1119-1144` |
| **P1-1** | **P1** | 维度 1 / 3 | **潜在联机 Desync 炸弹**：冷启动 `Growth35.Ready == false` 时 `HeroCache` 内 `HeroDataCS.wID == 0`，`InitHeroDataStoneAttibute` 传 `V_11.wID` 而非真实英雄 ID；一旦修复 `P0-1` 启用联机预设宝石，双端冷/热状态不同即第 1 帧 Desync | `Moba.HeroCache::LoginHeroInit @ IL_0001`、`HeroData::InitHeroDataStoneAttibute @ IL_01C8`、`ActorInfo::InitHeroDataStoneAttibute @ IL_01C8` |
| **P1-2** | **P1** | 维度 3 | 联机 `HandleMatchInit` 构造 `CSTeamRoleSkill` 时未填充 `stRoleSkill.SkillList[0..1]`（全为 `0`），导致联机全场 10 名英雄无召唤师技能 | `WemobaLanSession.cs:710-762`、`PlayerSkillProxy::GetPlayerSkillVirtualRoleId @ IL_00AF` |
| **P2-1** | **P2** | 维度 3 | `BattleCreator::UpdateHeroPos` 在 `gameType == 0 && IsPVC55Mode()` 下读取本机 `PvpAchievementInfo.dw5V5Count > 1000` 切换蓝方寻路数组（当前离线恒为 `0` 未触发，若未来持久化累加场次过千会致联机 AI 分路 Desync） | `Moba.BattleCreator::UpdateHeroPos @ IL_042E..IL_0473` |
| **P2-2** | **P2** | 维度 4 | `WemobaLanDetRandom::DetRangeInt` 联机时直接推进 `battle.m_BattleRand.NextRange`，与 `DamageCalculator::CriCoe` 暴击判定共用同一 `RandSeq` 状态流 | `WemobaLanDetRandom.cs:70-73`、`DamageCalculator::CriCoe @ IL_007A` |
| **P2-3** | **P2** | 维度 1 | 局内 2~15 级升级时 `ActorInfo::LevelUpAttrInc` 先按旧 `MaxHP` 比例缩放 `CurHP`、后叠加每级成长生命宝石（`AttrType 37`），升级瞬间新增的宝石血上限未同步补入当前血量（初生满血正常，双端一致不 Desync） | `MAMI_Logic.ActorInfo::LevelUpAttrInc @ IL_02BB..IL_02F1` |

---

## 二、维度一：宝石系统深度核查（`GodsGems` / `PVPStoneCache` / `VersusStones39` / `AdventureStones34`）

### 2.1 架构拆解：`v55-merged` 中的两套独立宝石管线
通过全程序集交叉引用扫描（`scan_custom18_xrefs.txt`），`v55-merged` 中的宝石系统严格分为**对战宝石（PVP 6 页宝石）**与**闯关镶嵌宝石（PVE 英雄身上 6 槽宝石）**两条互不干扰的管线：
1. **对战宝石管线（PVP / 单机 1v1·3v3·5v5·大乱斗·克隆·无限火力 / 离线排位 / 异地联机）**：
   - 存储与 UI：`LoadingArtwork`（内部日志前缀 `[GodsGems]`）+ `PVPStoneCache` + `VersusStones39` + `VersusStoneLevels40` + `LocalPreferences41`。
   - 局内注入入口：`MAMI_Logic.HeroData::InitHeroDataAttibute @ IL_0476..IL_0484`（1 级出生）与 `MAMI_Logic.ActorInfo::LevelUpAttrInc @ IL_02E3..IL_02F1`（2~15 级升级），仅当 `VersusStones39::Applies(actorInfo) == true` 时生效。
   - `VersusStones39::Applies(ActorInfo)`（`IL_0000..IL_003B`）判定条件：`!LoadingArtwork.OfflineAdventureActive() && !LocalArena18.Offline() && MobaGameType.gameType == 0 && actorInfo != null && actorInfo.battleActor is BattleHero`。
2. **闯关镶嵌宝石管线（冒险闯关 / 挑战 / 英雄养成面板战力）**：
   - 存储与 UI：`AdventureStones34`（`PlayerPrefs` 键 `Adventure.Stones.<heroId>.0..5`）+ `InitialStones37`（默认自动配装）+ `RoleAttributeTable::GetHeroCombatScore`。
   - 局内注入入口：`HeroData::InitHeroDataStoneAttibute @ IL_0000` 与 `ActorInfo::InitHeroDataStoneAttibute @ IL_0000` 在 `LoadingArtwork.OfflineAdventureActive() == true` 时直接 `ret` 退出 PVP 宝石逻辑，改由 `Growth35::Apply(actor)` 直接注入包含闯关宝石在内的 `HeroDataCS.AttrVal`。

---

### 2.2 `[P0-1]` 预设宝石数组 `GemDefaults` 等级越界（`20X9` vs `1~5` 级上限）导致人机与联机全员 0 宝石、单机未改页玩家吃 9 级宝石

#### 精确位置
- `LoadingArtwork::.cctor @ IL_0045..IL_007B`
- `VersusStoneLevels40::FindStone(System.UInt32) @ IL_0000..IL_002A`
- `VersusStones39::SelectPage(System.Byte, MAMI_Logic.ActorInfo) @ IL_0000..IL_0064`
- `VersusStones39::ReadScheme(System.Byte, System.Int32, System.String[]) @ IL_0000..IL_00C4`
- `LoadingArtwork::EnsureGemPages() @ IL_0086..IL_00E5` 与 `LoadingArtwork::ReadGemPage(MOBAProtocol.StoneScheme, System.String) @ IL_0000..IL_0048`
- `wemoba-lan/client-patch/patcher/WemobaPatcher.cs:900-910`（Hook `H-09`）

#### 字节码实证与根因链条
1. **`LoadingArtwork::GemDefaults` 硬编码了 9 级宝石 ID（尾号 `9`）**：
   `LoadingArtwork::.cctor @ IL_0045..IL_007B` 初始化了 6 套预设字符串：
   - `[0]`（战士 `HeroType=1`）：`"2019 2049 2059 2029 2039 2099"`
   - `[1]`（法师 `HeroType=2`）：`"2029 2069 2099 2019 2049 2059"`
   - `[2]`（刺客/射手 `HeroType=3`）：`"2039 2079 2109 2019 2059 2049"`
   - `[3]`（辅助/坦克 `HeroType=4`）：`"2019 2059 2049 2039 2079 2109"`
   - `[4]`（通用回退默认）：`"2029 2069 2099 2019 2049 2079"`
   - `[5]`（第 6 页默认）：`"2039 2079 2109 2019 2029 2059"`
2. **`VersusStoneLevels40::FindStone` 硬锁 1~5 级（尾号 `1..5`）**：
   `VersusStoneLevels40` 是 `v55-merged` 后期引入的对战宝石 5 级平衡锁，`FindStone(uint id)`（`IL_0000..IL_002A`）执行：
   ```csharp
   if (id < 2011u || id > 2105u) return null;
   uint lv = id % 10u;
   if (lv == 0u || lv > 5u) return null;
   // 且进一步核验 PreciousStoneDesc.bLevel >= 1 && bLevel <= 5
   ```
   因此 `GemDefaults` 中的 **全部 36 个 `20X9 / 2109` ID 传入 `FindStone` 时 100% 返回 `null`**！
3. **路径 A（`bSchemeId == 255`）——单机全部 9 名 AI 人机 + 联机全场 10 名英雄全部变成 0 宝石**：
   - 单机 PVC 与离线排位中，`VersusStones39::SelectPage(playerPage, actorInfo)` 仅对本地玩家本人（同阵营且 `ActorId == OwnerPlayerObjID` 或 `QueryHeroIndex == 0`）返回 `playerPage (1..6)`，其余 9 名 AI 人机均返回 `255`。
   - 异地联机中，`WemobaPatcher.cs:900-910`（Hook `H-09`）在 `VersusStones39::SelectPage` 入口注入 `if (LanHooks.IsOnlineMatch()) return 255;`，蓝红双方 10 名英雄全部返回 `255`。
   - `PVPStoneCache::GetSchemeProperty(255, heroid, false)` 调用 `VersusStones39::ReadScheme(255, heroid, LoadingArtwork.GemDefaults)`；`ReadScheme @ IL_0083` 对 `GemDefaults` 拆分出的每个 token 调用 `VersusStoneLevels40::FindStone`——全部返回 `null`，最终构造出的 `StoneScheme` 有效槽位数 `bStoneSlotNum == 0`，**属性加成恒为 0**。
4. **路径 B（`bSchemeId` 为 `1..6`）——单机本地玩家「未编辑页 9 级宝石 vs 已编辑页 5 级宝石」倒挂**：
   - `LoadingArtwork::EnsureGemPages @ IL_0086..IL_00E5` 初始化本地 6 页内存缓存时，先直接用 `int.Parse` 把 `GemDefaults[i]` 里的 `2019..2109` 填入 `StoneScheme.StoneSlotList`（不过滤等级），然后再调用 `LoadingArtwork::ReadGemPage(scheme, PlayerPrefs.GetString(...))`。
   - 若玩家**从未在宝石 UI 手动修改保存过该页**，`PlayerPrefs` 返回 `""`，`ReadGemPage @ IL_0001..IL_000B` 判断 `string.IsNullOrEmpty(saved)` 直接 `ret` 返回，**跳过了 `IL_0013` 的 `VersusStoneLevels40::ReadLegacySlots`（将尾号 `6..9` 降级钳制到 `5`）**！
   - 进入单机战斗后，`VersusStones39::ReadScheme(1..6, ...)` 直接返回 `PVPStoneCache::GetStoneScheme(1..6)`，而 `PVPStoneCache::GetSchemeProperty @ IL_004D` 调用的是原版 `PVPStoneCache::GetPStoneDesc`（直接查 `GameDataMgr` 全量宝石表，不走 `VersusStoneLevels40::FindStone`），使未改页玩家在单机中获得 **9 级满级宝石属性**；而玩家一旦进宝石页调整并保存，`BuildGemCatalog` 与 `ValidGemSlots @ IL_0023..IL_003E` 只允许 `1..5` 级，战力反而骤降到 5 级，与此同时场上 9 个 AI 则是 0 宝石。

#### 影响范围
- 异地联机（1v1 / 3v3 / 5v5）：全场 10 名英雄无任何宝石加成（双端一致为 0，**当前不引发 Desync**，但对战前期攻防血量与攻速移速手感偏肉/偏慢）。
- 单机对战（1v1 / 3v3 / 5v5 / 大乱斗 / 克隆 / 无限火力）及离线排位：全部 9 名 AI 人机 0 宝石；玩家本人未改页吃 9 级宝石、改过页吃 5 级宝石。

#### 最小修复方案
1. 在 `WemobaPatcher`（或 `LanHooks::EnsureBootstrap` 启动钩子）中将 `LoadingArtwork.GemDefaults[0..5]` 中的所有 `20X9` / `2109` 替换为 5 级封顶 ID `20X5` / `2105`（如 `"2015 2045 2055 2025 2035 2095"` 等），并在 `EnsureGemPages` 末尾统一过一遍 `VersusStoneLevels40.ReadLegacySlots`。
2. **强制前置条件**：修复 `GemDefaults` 时**必须同步实施下节 `[P1-1]` 修复**，否则联机预设宝石一旦非空，冷/热启动差异将立即引发帧同步 Desync！

---

### 2.3 `[P1-1]` 潜在联机帧同步 Desync 炸弹：`InitHeroDataStoneAttibute` 传 `HeroCache` 的 `V_11.wID`（冷启动恒为 `0`）

#### 精确位置
- `Moba.HeroCache::LoginHeroInit(System.Collections.Generic.List<MOBAProtocol.HeroDataCS>) @ IL_0000..IL_0104`
- `Moba.HeroCache::GetHeroSeverDataByID(System.Int32) @ IL_0000..IL_0016`
- `MAMI_Logic.HeroData::InitHeroDataStoneAttibute(System.Int32, System.Boolean, System.Int32) @ IL_010A..IL_01D2`
- `MAMI_Logic.ActorInfo::InitHeroDataStoneAttibute(System.Int32, System.Boolean, System.Int32) @ IL_010A..IL_01CE`

#### 字节码实证与根因链条
1. 登录初始化时，`Moba.HeroCache::LoginHeroInit @ IL_0001` 执行 `Growth35.Ready = false;`，随后为所有图鉴英雄调用 `HeroCache::GetHeroSeverDataByID(heroId)`。当 `Growth35.Ready == false` 时，`GetHeroSeverDataByID @ IL_0000..IL_0010` 返回一个空 `new HeroDataCS()`，**其 `wID` 字段为 `0`（而非 `heroId`）**！
2. 全库搜索 `Growth35::Prepare()` 调用点（共 5 处）仅位于：`HeroInfoContainCtrl::OnShow`、`HeroListPanelCtrl::OnShow`、`PVEHeroSelecetCtrl::OnShow`、`PVEAdventureModeCtrl::OnShow`、`HeroPStonePanel::OnShow`。若玩家启动游戏后直接点击「对战模式 -> 创建/加入联机房间」，**`Growth35.Ready` 全程保持 `false`**，`HeroCache.GetHeroDataByID(id, false).heroSeverData.wID` 全程为 `0`！
3. 查看 `HeroData::InitHeroDataStoneAttibute`（1 级出生）与 `ActorInfo::InitHeroDataStoneAttibute`（2~15 级升级）的 IL：
   ```
   IL_010A: call Moba.MBHeroData Moba.HeroCache::GetHeroDataByID(System.Int32, System.Boolean) // 传入 this.ID / this.iRole, false
   ...
   IL_0123: callvirt MOBAProtocol.HeroDataCS Moba.MBHeroData::get_heroSeverData()
   IL_0128: stloc.s V_11
   ...
   IL_01BB: call System.Byte PVPStoneCache::GetCurUseScheme()
   IL_01C1: ldarg.0 ... call System.Byte VersusStones39::SelectPage(System.Byte, MAMI_Logic.ActorInfo)
   IL_01C6: ldloc.s V_11
   IL_01C8: ldfld System.UInt16 MOBAProtocol.HeroDataCS::wID   // <-- BUG：读取了 V_11.wID 而非 this.ID / this.iRole！
   IL_01CD: ldc.i4.0
   IL_01CE: call PVPStoneCache::GetSchemeProperty(System.Byte, System.Int32, System.Boolean)
   ```
4. 在 `VersusStones39::ReadScheme(255, heroId, presets)` 中，`HeroCache.GetHeroType(heroId)` 根据 `heroId` 查表决定选用 `presets[0..3]`（战士/法师/刺客/坦克专属预设）还是回退 `presets[4]`（当 `heroId == 0` 查不到职业时）。
5. **双端失步推演**：一旦修复 `[P0-1]` 使 `presets[0..4]` 生效：
   - 手机 A（冷启动直接进联机房间）：`Growth35.Ready == false` -> 10 名英雄的 `V_11.wID` 全是 `0` -> 全部套用 `presets[4]`（法系通用宝石）。
   - 手机 B（进房前打开过一次英雄列表）：`Growth35.Ready == true` -> 10 名英雄的 `V_11.wID` 为真实 `heroId` -> 战士套用 `presets[0]`、刺客套用 `presets[2]`、坦克套用 `presets[3]`。
   - 结果：**开局第 1 帧双方 10 名英雄的血量、攻击力、法强、护甲即产生差异，立刻帧同步 Desync！**

#### 最小修复方案
在 `WemobaPatcher` 中对 `MAMI_Logic.HeroData::InitHeroDataStoneAttibute` 与 `MAMI_Logic.ActorInfo::InitHeroDataStoneAttibute` 打补丁（或 Hook `PVPStoneCache::GetSchemeProperty` / `VersusStones39::SelectPage`）：将传给 `GetSchemeProperty(page, heroId, false)` 的 `V_11.wID` 替换为 `HeroData::ID` / `ActorInfo::iRole`（真实角色 ID）。

---

### 2.4 `[P2-3]` 局内升级每级生命上限宝石（`EN_ATTR_MAX_HP_LV`）结算顺序微瑕 & 宝石其余子系统正常实证

- **`[P2-3]` 局内升级 `CurHP` 缩放早于成长宝石重算**：
  - 1 级出生时：`HeroData::InitHeroDataAttibute @ IL_044A..IL_0484` 虽先设置 `CurHP` 再调 `InitHeroDataStoneAttibute`，但紧接着 `ActorInfo::FillActorInfo @ IL_008D` 调用 `ActorInfo::FreshFBAttribute @ IL_01BF` 将英雄 `CurHP` 刷满为 `GetAttrValue(EN_ATTR_MAX_HP)`，**故泉水出生时满血正常**。
  - 2~15 级局内升级时：`ActorInfo::LevelUpAttrInc @ IL_02BB..IL_02F1` 先根据升级前后的基础 `MaxHP` 等比增加 `CurHP`，随后在 `IL_02F1` 才调用 `ActorInfo::InitHeroDataStoneAttibute(level, false, 10000)` 增加每级成长生命宝石（`AttrType 37`，如 5 级成长生命石每级约 +20~40 HP），且 `InitHeroDataStoneAttibute` 未消费 `resetHP/ratio` 参数，导致升级瞬间该颗成长宝石新增的几十点上限只进了 `MaxHP` 未同步加到 `CurHP`。此为官方原版既有顺序，双端完全确定性一致，**无 Desync 风险**。
- **[正常实证] 局内升级宝石无翻倍叠加（`ReadForLocalVersusGemGrowth`）**：
  - 官方原版曾在 `LevelUpAttrInc` 中用 `GetAttrValue`（含装备/Buff `mAddVal`）回写 `SetAttrBase`，若叠加强制重算会把装备属性翻倍焊死进基础值。`v55-merged` 已注入 `ActorInfo::ReadForLocalVersusGemGrowth @ IL_0000..IL_0024`，在 `VersusStones39::Applies(this) || BattleUitls::IsUNLIMITED()` 时改读纯净的 `ActorAttribute::GetAttrBase`，**验证确认无任何宝石或装备属性升级翻倍 Bug**。
- **[正常实证] 闯关/冒险宝石镶嵌与战力计算（`AdventureStones34` / `InitialStones37` / `GodxBotRoster::LocalGemHero`）**：
  - `AdventureStones34::Recalculate @ IL_0015..IL_0045` 每次镶嵌/卸下或加载方案时，先调用 `Array.Clear(hero.AttrVal, 0, hero.AttrVal.Length)` 彻底清零，再调用官方 `RoleAttributeTable::GetHeroCombatScore`（含 `AddOnePreciousStoneAttr` 与 `AddPreciousStoneExtraAttr` 套装奖励）及 `HeroCache::UpdateHeroAtt`，**绝无翻倍叠加或属性错位**。
  - `InitialStones37::Apply` 在无 `Adventure.Stones.<id>.*` 本地存档时按英雄定位自动填满 6 颗不同大类的宝石。
  - `GodxBotRoster::LocalGemHero` 全库仅在 `GodxBotRoster::Begin @ IL_0001, IL_001D` 写入 2 次，全库 **0 次读取**，为已废弃静态字段，无任何副作用。

---

## 三、维度二：英雄基础数值、成长星阶装备属性核查（`Growth35` / `GodxModesLocal` / `#38`）

### 3.1 `[P0-2]` 离线竞技场（`GodxModesLocal`）严重数值退化：全员 1 级裸装白板 + 1 级技能 + 冷启动 UI 1 级 + 防守人机随机皮肤被覆盖

#### 精确位置
- `GodxModesLocal::PrepareArena() @ IL_0000..IL_0055`（由 `OffLineArenaCtrl::OnShow @ IL_0000` 调用）
- `GodxModesLocal::ArenaHeroData(MOBAProtocol.HeroDataCS) @ IL_0000..IL_001C`（由 `Moba.ArenaBattleCreator::BeginCreateBattle @ IL_0069, IL_00D4` 调用）
- `GodxModesLocal::CreateArenaTeam(...) @ IL_0360..IL_03F5`（由 `Moba.NetBattleCreator::CreateBattleTeam @ IL_0006` 调用）
- `GodxModesLocal::ArenaCreated(Moba.Battle) @ IL_0000..IL_0098`（由 `Moba.ArenaPhase_Running::OnEnter @ IL_0001` 调用）
- 对比参照：`LocalArena18::InitSide @ IL_0033, IL_0060` 与 `LoadingArtwork::BindAdventurePlayer @ IL_0096`
- 补丁关联：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs:1119-1144`（`ApplyFeatureCArenaBotSkins`）

#### 字节码实证与根因链条
1. **`GodxModesLocal` 接管后使 `LocalArena18::Offline()` 永久为 `false`**：
   全库交叉引用（`xref_LocalArena18.txt`）证实，`v55-merged` 已将离线竞技场所有 UI 与战斗入口切换至 `GodxModesLocal`，旧版 `LocalArena18::Open`、`Challenge`、`Supply`、`InitSide` **全库 0 外部调用**，`LocalArena18::active` 永远为 `false`。
2. **局内 6 名英雄全部退化为 1 级 PVP 裸装白板（丢失 75 级 5 星金品满装满宝石属性）**：
   - `GodxModesLocal::CreateArenaTeam @ IL_03D0..IL_03D8` 调用 `BattleTeam::CreateHero(..., level: 1, skinId)` 创建蓝红双方共 6 名英雄。
   - 在 `HeroData::InitHeroDataAttibute @ IL_0250` 中，原本有 `if (LocalArena18.Offline())` 分支；由于 `LocalArena18.Offline()` 恒为 `false`，且 `GodxModesLocal::CreateArenaTeam` 与 `ArenaCreated` **均漏调了 `Growth35::Apply(actor)`**（对比旧版 `LocalArena18::InitSide @ IL_0033` 调用了 `ApplyGrowth -> Growth35::Apply`，冒险模式 `LoadingArtwork::BindAdventurePlayer @ IL_0096` 也调用了 `Growth35::Apply`），双方 6 名英雄仅加载了 `HeroAttrDesc` 1 级 PVP 白板属性（仅约 500~700 血、50~65 攻击，0 星阶加成、0 闯关装备、0 闯关宝石，正常 75 级满养成英雄应有 20,000~35,000 血量与高额双攻双防）！
3. **局内 6 名英雄所有技能停留在 1 级（未初始化满级技能）**：
   - `Moba.ArenaBattle::OnInit @ IL_0063` 绑定的是 `BattlePveMobaSkillPtSystem`（其 `GetSkillInitLevel() @ IL_0000` 返回 `1`）。
   - 旧版 `LocalArena18::InitSide @ IL_0060` 专门调用 `LocalArena18::FullSkills(battle, actor)` 将竞技场英雄主动/被动技能升至满级；`GodxModesLocal` 漏掉了这一步，导致双方 6 名英雄全场只能用 1 级技能互殴（竞技场无兵线升级机制，全场无法升技能）。
4. **冷启动直进离线竞技场面板显示 1 级白板战力**：
   - `OffLineArenaCtrl::OnShow -> GodxModesLocal::PrepareArena` 未调用 `Growth35::Prepare()`。若玩家启动游戏后未先点开「英雄」或「闯关」就直进「竞技场」，`Growth35.Ready == false`，`OffLineArenaTeamHeroCtrl::UpdateItem -> GodxModesLocal::TeamHero -> LoadingArtwork::GetAdventureHeroData @ IL_002A..IL_007E` 会走兜底分支创建 `wLevel = 1`、默认初始星级、0 战力的临时 `HeroDataCS`。
5. **`GodxModesLocal::ArenaHeroData` 抹掉了 `WemobaPatcher` Feature C 的防守人机随机皮肤**：
   - `WemobaPatcher.cs:1119-1144` 已正确修补 `GodxModesLocal::ArenaTeam`，在构建敌方防守阵容 `stTeamB` 时调用 `LanHooks.PickArenaBotSkin(heroId)` 将随机非原皮皮肤 ID 写入 `stTeamB.SkinList[i]`。
   - `Moba.ArenaBattleCreator::BeginCreateBattle @ IL_009C..IL_00D9` 将 `stTeamB.SkinList[i]` 赋给临时 `V_7.dwUsingSkin` 后调用 `GodxModesLocal::ArenaHeroData(V_7)`。
   - 但 `GodxModesLocal::ArenaHeroData(HeroDataCS h) @ IL_0001..IL_0016` 直接执行 `HeroCache.GetHeroDataByID((int)h.wID, true)` 并返回玩家本机缓存中的 `MBHeroData`（完全丢弃了入参 `h.dwUsingSkin`）！随后 `GameContext::InitLocalTeam @ IL_00C8..IL_00D5` 从该 `MBHeroData.heroSeverData.dwUsingSkin` 取皮肤，导致防守方 AI 的皮肤被强制覆盖成玩家自己在该英雄上保存的皮肤（绝大部分为 `0` 原皮）。

#### 最小修复方案
在 `WemobaPatcher` 的 Feature C（或 Arena 专项修复钩子）中：
1. 在 `GodxModesLocal::PrepareArena()` 入口前置调用 `Growth35.Prepare()`；
2. 在 `GodxModesLocal::ArenaCreated(Battle battle)`（或 `CreateArenaTeam` 末尾）遍历 `battle.BlueTeam.Members` 与 `battle.RedTeam.Members`，逐一调用 `Growth35.Apply(actor)` 与 `LocalArena18.FullSkills(battle, actor)`；
3. 后置拦截 `GodxModesLocal::ArenaHeroData(HeroDataCS h)`：当入参 `h != null` 时，基于克隆后的 `HeroDataCS`（保留原 `AttrVal` 等养成数据，但将 `dwUsingSkin` 设为 `h.dwUsingSkin`）通过 `MBHeroData.CreateHeroDataBySeverData` 返回独立实例，既保留 75 级养成面板又不污染玩家本地 `HeroCache` 皮肤。

---

### 3.2 其余模式与英雄 `#38`（孙悟空）数值正常实证

1. **冒险/闯关与挑战模式（`Growth35` + `LoadingArtwork` + `GodxModesLocal`）——验证正常**：
   - `PVEAdventureModeCtrl::OnShow @ IL_0000` 与 `PVEHeroSelecetCtrl::OnShow @ IL_0000` 均前置调用 `Growth35::Prepare()`。
   - `Growth35::Build(int id)`（`il_Growth35.txt`）对每个有效英雄确定性构造：`wLevel = 75`、`bStar = 5`、`bColor = 最大品阶（金品）`、6 件顶阶满强化装备（`astWearedArmList`）+ 6 颗闯关宝石（`InitialStones37::Apply` / `AdventureStones34`），随后调用官方原版 `RoleAttributeTable::GetHeroCombatScore` 计算 `HeroDataCS.AttrVal[0..69]`。
   - 进入闯关战斗后，`LocalBattleDriver::Start @ IL_0015` 调用 `LoadingArtwork::BindAdventurePlayer(battle) @ IL_0096`，对所有出战英雄执行 `Growth35::Apply(actor)`，将 `HeroDataCS.AttrVal` 逐项写入 `ActorAttribute::SetAttrBase` 并同步补满 `CurHP (1) = MaxHP (2)`、`CurMP (6) = MaxMP (5)`，公式与原版 PVE 100% 一致，无 0 血/0 攻或翻倍。
2. **单机对战（1v1 / 3v3 / 5v5 / 大乱斗 / 克隆 / 无限火力）与离线排位（`GodxRankedLocal`）——验证正常**：
   - 全部设置 `MobaGameType.gameType = 0`（`PVCMobaBattle`），走 `HeroData::InitHeroDataAttibute` PVP 分支，从 `HeroAttrDesc` 读取 1 级基础属性与每级成长属性，**严格屏蔽局外 75 级 `Growth35` 养成属性**。
   - 单机模式下 `Moba.BattleHero::ApplyEnemyDifficultyStats @ IL_0000..IL_00A1` 仅对敌方人机队伍（`!BattleUitls.IsPlayerTeam(this)`）根据 `AIBattleSetting.GetBevAI_LVL()` 施加官方难度补偿：`lvl == 0` 时对 `MaxHP (2)`、`ATK (8)`、`MAGIC (23)` 乘算 `+5%`（`IncAttrMul 500`），`lvl == 1` 时 `+10%`（`1000`），`lvl >= 2` 时 `0%`；且同步刷新 `CurHP = GetAttr(MaxHP)`。
3. **英雄 `#38`（孙悟空）及全图鉴特殊 ID 排查——验证正常**：
   - 使用 `CheckHero38.exe` 扫描全部 18 个注入自定义类中 `[21..105]` 的所有整数常量引用：英雄 ID `38` **仅出现在 `GodxLocalSkin`**（`HeroId = 38, SkinId = 65500`），用于克隆 `10382` 皮肤条目挂载本地自定义皮肤模型与贴图，**零属性表、零技能表、零伤害逻辑触碰**。
   - `BattleCreator::CreateBattleHero` 中 `99 -> 34, 100 -> 35, 101 -> 36` 为官方原版剧情映射 ID，且已被 `HeroCache::HasRosterPortrait` 与 `LocalArena18::Valid` 正确排除在常规选人池之外。

---

## 四、维度三：联机对局双端英雄与宝石数值一致性核查（防帧同步 Desync）

### 4.1 `WemobaLanSession::HandleMatchInit`（`693-786`）逐项一致性核验矩阵

| 核查项 | 蓝方手机 A 与红方手机 B 的构造路径 | 本地缓存隔离性 | 双端是否 100% 字节级一致 |
| :--- | :--- | :--- | :---: |
| **1~10 号英雄 ID 与皮肤 ID** | `WemobaLanDetRandom.ResolveMatchRosterDeterministically(init)` 基于服务端 `init.RandomSeed` + `LocalArena18.Valid` 确定性解析 | 不读本地皮肤选中状态，只用 `init.Roster` + `RandomSeed` | **100% 一致** |
| **`MBHeroData` 实例构造** | `new HeroDataCS { wID = heroId, dwUsingSkin = skinId }` -> `MBHeroData.CreateHeroDataBySeverData(hcs)`（`IL_0000..IL_001A`） | 不读本机 `HeroCache.AllHeroList` 里的 75 级 `AttrVal`/星阶/装备 | **100% 一致** |
| **英雄初始等级 / 星阶 / 局外装备** | `MobaGameType.gameType = 0`（`PVCMobaBattle`），全员 1 级出生，读静态 ResDB `HeroAttrDesc` | 100% 隔离本地 `Growth35` / `AdventureStones34` | **100% 一致** |
| **单机敌方 AI 难度属性加成** | `WemobaPatcher.cs:895-898`（Hook `H-08`）拦截 `BattleHero::ApplyEnemyDifficultyStats` 直接 `ret`，且 `AIBattleSetting.SetBevAI_LVL(0)` | 即使两台手机单机人机难度设置不同，联机下加成恒为 0 | **100% 一致** |
| **对战 6 页宝石属性** | `WemobaPatcher.cs:900-910`（Hook `H-09`）强制 `VersusStones39::SelectPage` 返回 `255` | 完全不读本机 `PlayerPrefs` 6 页宝石；当前因 `P0-1` 双端恒为 0 宝石（**注：修 `P0-1` 前必先修 `P1-1`**） | **当前 100% 一致（0 宝石）** |
| **局内买装 / 卖装 / 加点** | `WemobaPatcher` `H-10` 禁用真人槽位自动买装/加点 AI；`H-11` 拦截商店与加点转为扩展帧指令 `ExtCmdId 16..19`，由 `WemobaLanLockstepDriver.cs:378-466` 在权威帧统一执行 | 双端在同一 `FrameNo` 按相同金币/技能点扣减与加属性 | **100% 一致** |
| **物理帧率与半帧开关** | `ctx.bcparams.framePerSecond = 15; DecimalMath.iFramesPerSecond = 15; ctx._HalveFramInit = true; ctx._HalveFram = false;` | `ForceDisableHalveFrame()` 每帧强制锁死，不受本地画质/省电设置影响 | **100% 一致** |
| **召唤师技能（`CSTeamRoleSkill`）** | `HandleMatchInit` 仅设 `iSkillCnt = 2`，未写 `SkillList[0..1]`（全为 `0`） | 双端一致为空（无 Desync），但召唤师技能缺失（见 `[P1-2]`） | **一致为空（需补齐功能）** |
| **5v5 AI 出生寻路分路表** | `BattleCreator::UpdateHeroPos @ IL_042E` 读取本机 `RoleInfoCache.PvpAchievementInfo.dw5V5Count > 1000` | 当前 `v55-merged` 恒为 `0` 故一致，但属潜在隐患（见 `[P2-1]`） | **当前一致（建议加固）** |

---

### 4.2 `[P1-2]` 联机全场 10 人召唤师技能未装载（`CSTeamRoleSkill.SkillList` 全为 `0`）

#### 精确位置
- `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:710-762`
- `wemoba-lan/client-patch/runtime/LanProtocol.cs:96, 369`
- `Moba.Skill.PlayerSkillLoaderProxyLocal::OnCreateHeroCallback() @ IL_0000..IL_0040`
- `Moba.Skill.PlayerSkillProxy::GetPlayerSkillVirtualRoleId(Moba.BattleActor, System.Int32) @ IL_0000..IL_0138`

#### 根因与影响
1. 单机选人流程中，`PVPSystemCtrl::BigPVE5Fuc` 先创建空 `CSTeamRoleSkill`（`iSkillCnt = 2`），随后进入 `PVPHeroSelectCtrl::ShowTalentSkills @ IL_0082..IL_00EA`，由选人界面调用 `TalentSkillMgr::GetHeroLastChooseSkill` 将真实召唤师技能 VirtualRole ID 填入 `BattleServerLogicCtrl.stTeamASkill.astRoleSkillList[0].stRoleSkill.SkillList[0..1]`。
2. 联机模式下，`WemobaLanSession::HandleMatchInit` 直接从房间切入 `"MobaEntry"` 战斗场景（不经过 `PVPHeroSelectCtrl::CheckStart`），虽然在 `710-762` 行创建了 `teamASkill` 与 `teamBSkill` 并设置了 `stRoleSkill.iSkillCnt = 2`，但**从未将 `slotEntry.SummonerSkillId`（及副召唤师技能）写入 `stRoleSkill.SkillList[0]` 与 `SkillList[1]`**。
3. `MOBAProtocol.RoleSkillUsed::.ctor @ IL_0007` 初始化 `SkillList = new int[3]`（默认全 `0`）。局内 `PlayerSkillLoaderProxyLocal::OnCreateHeroCallback @ IL_0024..IL_003F` 读到 `V_0 == 0`、`V_1 == 0` 后直接跳过 `LoadSkill`，导致联机对局中**所有玩家与 AI 均无召唤师技能可用**（由于双端读到的都是 `0`，不会引起 Desync，但损失了闪现/治疗/疾跑等核心战术技能）。

#### 最小修复方案
1. 在选人阶段（`WemobaLanNativeRoomUI` / `PVPHeroTalentSkillChooseCtrl`）将玩家当前选择的 1~2 个召唤师技能 VirtualRole ID 同步到 `WemobaLanSession` 并随 `SELECT_HERO_REQ` 上报服务端（若协议暂只传单字段或用位打包，可低 16 位存技能 1、高 16 位存技能 2，并对未选/AI 槽位用确定性默认召唤师技能兜底）。
2. 在 `WemobaLanSession::HandleMatchInit` 中按 `canonicalMapId == 1901 ? 1 : 2` 设置 `iSkillCnt`，并将权威解析后的召唤师技能 VirtualRole ID 写入 `teamASkill / teamBSkill` 对应槽位的 `stRoleSkill.SkillList[0..1]`；同时在 `TalentSkillMgr::IsOpenTalentSkillSystem` 上对联机 5v5 确保恒返回 `true`（1v1/3v3 按原版规则恒为 `false`）。

---

### 4.3 `[P2-1]` `BattleCreator::UpdateHeroPos` 读取本机 `dw5V5Count > 1000` 潜在分路 Desync 隐患

- **定位**：`Moba.BattleCreator::UpdateHeroPos(Moba.BattleStage) @ IL_0408..IL_0478`。
- **根因**：当 `MobaGameType.gameType == 0` 且 `mSavedBattle.IsPVC55Mode() == true`（联机 5v5 满足此条件）时，`IL_042E..IL_043D` 读取本机 `RoleInfoCache.PvpAchievementInfo.dw5V5Count`：若 `<= 1000` 传 `$$field-40` 给 `InitPVC5V5Mode` 设置 `BattleStage.blueBirthSeekPathID`，若 `> 1000` 则传 `$$field-41`。
- **现状评估**：经 `xref-field dw5V5Count` 与 `GodxRankedLocal::Load` 全量核验，`v55-merged` 离线环境下没有任何逻辑修改 `dw5V5Count`（恒为 `0`），因此当前双端 100% 走 `<= 1000` 分支。但为彻底杜绝未来扩展战绩统计时踩坑，建议在 `WemobaLanSession::HandleMatchInit` 中显式执行 `if (RoleInfoCache.PvpAchievementInfo != null) RoleInfoCache.PvpAchievementInfo.dw5V5Count = 0u;`（或显式预设 `ctx.redHeroSeekPath / ctx.blueHeroSeekPath`）。

---

## 五、维度四：全链路伤害数据、属性上限与确定性随机数核查

### 5.1 全链路伤害与战斗数值公式字节码核验（100% 官方原版，零篡改）

结合 `scan_custom18_xrefs.txt`（18 个 `v55-merged` 自定义类的全部 252 处外部调用点）与 `WemobaPatcher.cs` 全文审计：**`v55-merged` 与联机补丁均未改动任何伤害、穿透、暴击、吸血、护盾、冷却或防御塔/小兵/野怪属性计算逻辑**。唯一触碰点 `MAMI_Logic.DamageCalculator::DoPVCDamageMultiplier @ IL_0000` 仅前置了 `if (LocalArena18.Offline()) return;`，在单机与联机下恒为 `false`，且无难度 Buff 时英雄 `AttrType 68/69` 均为 `0 -> 10000`（`1.0x` 原值通过）。

以下为从 `MAMI_Logic.DamageCalculator`、`Moba.Skill.MobaSkill`、`Moba.Shield.ShieldContainerImp` 与 `Attr.CAttr/AttrLimit` 反编译核实的精确数学公式（定点数万分比基数 `10000 = 100%`）：

1. **护甲穿透与物理减伤系数 `DamageCalculator::ArmorCoe()`（`IL_000E..IL_00DF`）**：
   - 先算百分比穿透，后减固定穿透：
     $$\text{EffArmor} = \left\lfloor \frac{\text{Armor}_{(9)} \times (10000 - \text{ArmorPierceRate}_{(11)})}{10000} \right\rfloor - \text{ArmorPierce}_{(10)}$$
   - 当 $\text{EffArmor} \ge 0$ 时：$\text{ArmorCoe} = \left\lfloor \frac{100 \times 10000}{100 + \text{EffArmor}} \right\rfloor$；
   - 当穿透高于目标护甲致 $\text{EffArmor} < 0$ 时：$\text{ArmorCoe} = 10000 - \left\lfloor \frac{\text{EffArmor} \times 10000}{100} \right\rfloor$；
   - 最终钳制：$\text{Clamp}(\text{ArmorCoe}, 0, 13000)$（即 `[0%, 130%]`，**绝不产生负伤害或穿透溢出暴涨**）。
2. **法抗穿透与法术减伤系数 `DamageCalculator::CalcMagicArmorCoe()`（`IL_0000..IL_00F5`）**：
   - 同序先百分比法穿（`EN_ATTR_MD_PIERCE_RATE = 27`）再减固定法穿（`EN_ATTR_MD_PIERCE = 26`）：
     $$\text{EffMR} = \text{MagicDef}_{(24)} \times \left(1 - \frac{\text{MDPierceRate}_{(27)}}{10000}\right) - \text{MDPierce}_{(26)}$$
   - $\text{EffMR} \ge 0$ 时为 $\frac{100}{100 + \text{EffMR}}$，$< 0$ 时为 $1 - \frac{\text{EffMR}}{100}$，转万分比后同样 $\text{Clamp}(0, 13000)$（最高 `130%`）。
3. **物理 / 法术 / 真实伤害结算 `BaseHitValue()` + `CalcHitValue()`**：
   - 技能/普攻基础值 $B$：
     $$B = \frac{\text{ATK}_{(8)} \cdot \text{AtkPct}}{10000} + \frac{\text{MAGIC}_{(23)} \cdot \text{MagPct}}{10000} + \frac{\text{attr1} \cdot \text{attr1Coe}}{10000} + \frac{\text{MAGIC\_LV}_{(40)} \cdot \text{skillLv}}{10000} + \text{iDmgAddition}$$
   - **物理伤害（`dmgType == 0`）**：乘受击易伤与 `ArmorCoe` 后减固定物免 `PHY_REDUCTION (12)`；在 `CalcHitValue` 中若目标为生物（`IsBiology() == true`，防御塔与基地水晶不吃暴击）乘暴击倍率 `CriCoe()`，再乘算攻击方物伤加成 `(1 + ATK_DMG_RATE(46)/10000)` 与受击方易伤（注：原版字节码对 `AttrType 48` 物理受击易伤在 `BaseHitValue @ IL_011F` 与 `CalcHitValue @ IL_00CF` 均参与了乘算，属官方原版逻辑）。
   - **法术伤害（`dmgType == 1`）**：乘受击法术易伤与 `MagicArmorCoe` 后减固定法免 `MAG_REDUCTION (25)`，在 `CalcHitValue` 中乘算法伤加成 `AP_DMG_RATE (47)`（若目标 `noMagicHurt > 0` 则置 `HitType = 5` 免疫归 `0`）。
   - **真实伤害（`dmgType == 2`）**：完全跳过 `ArmorCoe`、`MagicArmorCoe`、固定减伤与暴击判定，直接输出 $B + \lfloor \text{SKILL\_EFFECT}_{(30)} \times \text{skillEffectCoe} / 10000 \rfloor$，最后统一叠加已损生命百分比伤害 `bloodPercentD4`（若有）。
4. **暴击率与暴击伤害 `CriRate()` & `CriCoe()`**：
   - 等级折算暴击率：`CriRate = CRI(18)*10000/behitLvCoe.iCriRate_D4 + CRI_RATE(19) - CRI_RESIST(20)*10000/atkLvCoe.iCriRate_D4 - CRI_RESIST_RATE(21)`。
   - **硬上限**：`DamageCalculator::CriRate @ IL_0101..IL_0107` 明确执行 `Clamp(V_8, 0L, 7000L)`，即 **实际暴击率硬上限为 70%（`7000`）**。
   - **暴击倍率**：`DamageCalculator::CriCoe @ IL_0094..IL_00B2` 为 `20000 + attacker.GetAttr(EN_ATTR_CRI_DAM_RATE = 22)`（基础 **200%** 暴击伤害 + 无尽刀锋等额外暴伤加成）。
5. **物理与法术吸血 `PhyHpSteal()` & `MagicHpSteal()`**：
   - 开头强制校验 `behit.battleActor.IsBiology()`（攻击防御塔/水晶不触发吸血）；
   - 吸血率经等级系数折算后 `Clamp(0, 10000)`（上限 100%），实际回复 = `dmg * iStealCoe / 10000 * stealRate / 10000`。
6. **全局属性上下限 `Attr.CAttr/AttrLimit::.cctor`（`IL_0000..IL_01FB`）**：
   - `EN_ATTR_MAX_HP (2)`：`[1, 99999999]`（最低保底 1 血，杜绝 0 血除零崩溃）
   - `EN_ATTR_ARMOR (9)` / `EN_ATTR_MAGIC_DEF (24)`：`[-1000000, 99999999]`
   - `EN_ATTR_ATK_SPEED (15)`：`[0, 25000]`（**攻速上限 2.50 次/秒 / 250%**）
   - `EN_ATTR_CD_REDUCTION (33)`：`[0, 4000]`（**常规模式冷却缩减上限 40%**；无限火力模式在 `MobaSkill::CalcCoolDown @ IL_0001..IL_006E` 独立走 `IsUnlimitedPvp()` 80% 减 CD 公式）
   - `EN_ATTR_TENACITY_RATE (32)`：`[0, 6000]`（**韧性上限 60%**）
   - `EN_ATTR_MOVE_SPEED (36)`：`[100, 522]`（**移速保底 100、硬上限 522**）
   - `EN_ATTR_ATK_STEAL_RATE (17)` / `EN_ATTR_CRI_RESIST_RATE (21)` / `EN_ATTR_MD_PIERCE_RATE (27)`：`[0, 10000]`（100%）
   - `EN_ATTR_ATK_DMG_RATE (46)` / `AP_DMG_RATE (47)` / `ATK_GET_DMG_RATE (48)` / `AP_GET_DMG_RATE (49)`：`[-7000, 20000]`（减伤最多 70%，增伤最多 +200%）
   - 其余未单独列出的正属性（如 `EN_ATTR_ATK = 8`、`EN_ATTR_MAGIC = 23`）在 `AttrLimit::GetLimit @ IL_0000..IL_0009` 中默认限制为 `[0, 99999999]`，无截断或溢出。
7. **护盾、防御塔递增伤害与小兵/大小龙成长**：
   - 护盾 `Moba.Shield.ShieldContainerImp`、防御塔攻击与仇恨判定（`Moba.BattleTower` / `ActorAITowerSensory` / `BevTowerCond*`）及野怪/兵线刷怪属性表（`ActorInfo::LoadRoleAttr`）在 `v55-merged` 与 `WemobaPatcher` 中均**零字节码修改**，单机与联机跳字伤害与面板数值 100% 忠于官方原版。

---

### 5.2 确定性随机数替换审计（`WemobaPatcher` H-12 & `WemobaLanDetRandom`）

1. **所有替换点核验**：
   - `WemobaPatcher.cs:943-1018`（Hook `H-12`）共替换了：
     - **11 个类型中的无参 `newobj System.Random::.ctor()` -> `LanHooks::CreateDetRandom()`**：`AIMapPathSystem`、`BevActionFollowTarget`、`BevActionPveEscape`、`BevActionPveMeansFight`、`BevActionPveSeekPath`、`BevActionSeekTarget`、`BevActionSoftBuff`、`BattleRandMgr`、`GetAroundPosNode`、`RandomSummonPosNode`、`RandomValidPosNode`。
     - **4 个目标类型中的 `UnityEngine.Random::Range(int, int)` -> `LanHooks::DetRangeInt(int, int)`**：主要命中 `Moba.AIMapPathSystem::GetHeroPvpPathID`（3 处 `IL_0028, IL_0049, IL_00B0`）。
   - **单机模式零干扰**：`CreateDetRandom` 与 `DetRangeInt` 开头均判断 `if (!WemobaLanSession.IsOnlineGame)`，单机下 100% 走原版 `new System.Random()` 与 `UnityEngine.Random.Range(min, max)`。
2. **`RandSeq::NextRange` 区间语义核验（无边界 Bug）**：
   - 反编译 `MAMI_Logic.RandSeq::Next() @ IL_0000..IL_002C`：`lLast = lLast * 214013L + 2531011L; return ((int)lLast >> 16) & 32767;`，返回值恒在 `[0, 32767]` 非负区间。
   - 反编译 `MAMI_Logic.RandSeq::NextRange(int iMin, int iMax) @ IL_0000..IL_0017`：当 `iMax == iMin` 返回 `iMin`，否则返回 `(Next() % (iMax - iMin)) + iMin`，**严格为左闭右开 `[iMin, iMax)`**，与 `UnityEngine.Random.Range(int, int)` 语义完全一致，不会产生数组越界或概率偏移。
3. **暴击率、随机伤害浮动与防御塔/野怪判定是否受误伤？**
   - **未受误伤**：`DamageCalculator::CriCoe @ IL_007A`（暴击判定）、`DamageCalculator::CalcHitValue @ IL_02CB`（闪避判定）、`RandBeat::OnBehit @ IL_0017`、`TriggerSkillPhaseEffectLocal::Do @ IL_0021` 原生即使用 `Battle.Rand`（`MAMI_Logic.RandSeq`），原本就不使用 `System.Random` 或 `UnityEngine.Random`；官方原版无随机伤害上下浮动机制（固定面板确定性结算）；防御塔与野怪索敌均为确定性几何距离与仇恨状态机，不调用随机数。
4. **`[P2-2]` `DetRangeInt` 复用 `battle.m_BattleRand` 的状态流耦合提示**：
   - `WemobaLanDetRandom::DetRangeInt`（`WemobaLanDetRandom.cs:70-73`）在联机局内直接调用了 `battle.m_BattleRand.NextRange(min, max)`，与 `DamageCalculator::CriCoe` 共用同一个 `RandSeq`。虽然在全同步帧逻辑内双端调用次数一致、不改变暴击统计分布，但若未来有仅本机执行的视觉或 UI 逻辑误调 `DetRangeInt`，会污染 `m_BattleRand` 导致后续暴击判定 Desync。
   - **最小加固建议**：在 `WemobaLanDetRandom` 中单独维护一个 `private static readonly RandSeq _auxLogicRand = new RandSeq();`，在 `SeedAll(seed)` 中用 `Mix32(seed ^ 0xD1B54A35u)` 独立 `BeginRandom`，让 `DetRangeInt` 调用 `_auxLogicRand.NextRange(min, max)`，与 `battle.m_BattleRand` 彻底隔离。
   - **全库其余 `Random` 残留排查（`scan_random_battle.txt`）**：`Moba.UIGlobalMethods`（加载界面小师妹随机提示文案，纯 UI 不影响战斗逻辑）、`BattlePveSingleRecordSystem / BattlePveMultiRecordSystem`（仅闯关掉落结算使用，联机 `PVCMobaBattle` 不执行），均确认**无联机 Desync 风险**。

---

## 六、修复优先级路线图建议（供后续排期参考，本次审计未做任何写入修改）

1. **第一优先级（修复离线竞技场数值崩坏 `P0-2`）**：
   - 在 `GodxModesLocal::PrepareArena` 补调 `Growth35.Prepare()`；在 `GodxModesLocal::ArenaCreated` 对蓝红双方 6 名英雄补调 `Growth35.Apply(actor)` 与 `LocalArena18.FullSkills(battle, actor)`；在 `GodxModesLocal::ArenaHeroData` 保留入参 `h.dwUsingSkin`，一步恢复离线竞技场 75 级满养成数值、满级技能与敌方人机随机皮肤。
2. **第二优先级（原子化捆绑修复宝石 `P0-1` + `P1-1`，严禁只修 `P0-1` 不修 `P1-1`）**：
   - 先修 `HeroData::InitHeroDataStoneAttibute` 与 `ActorInfo::InitHeroDataStoneAttibute` 传真实角色 ID（`this.ID` / `this.iRole`）替代 `V_11.wID`（拆掉 `P1-1` 联机 Desync 引信），再将 `LoadingArtwork.GemDefaults` 中的 `20X9 / 2109` 统一修正为 5 级 ID `20X5 / 2105` 并对 `EnsureGemPages` 跑 `ReadLegacySlots`，使单机玩家、单机 AI 与联机 10 名英雄全部公平享有完整的 5 级职业宝石加成且双端 100% 零 Desync。
3. **第三优先级（补齐联机召唤师技能 `P1-2` + 防御性加固 `P2-1` / `P2-2`）**：
   - 在 `WemobaLanSession::HandleMatchInit` 中填充 `teamASkill / teamBSkill` 的 `stRoleSkill.SkillList[0..1]`、归零或隔离 `dw5V5Count` 寻路分支，并将 `DetRangeInt` 切换至独立 `RandSeq` 实例。
