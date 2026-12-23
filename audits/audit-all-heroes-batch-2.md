# 全英雄只读审计报告（Batch 2/4）

- **来源 APK**：`game-adventure-v55-merged-a16.apk`（762,143,933 字节）
- **配置表基线**：`HeroDesc.bin` 共 101 条记录，其中可玩英雄（`bHeroState == 0`）**N = 73**（按 `wID` 升序排列）
- **本批切片**：Batch 2/4 = `all_heroes[floor(73/4) : floor(146/4)]` = `all_heroes[18:36]`，共 **18 位英雄**（`wID = 45..62`）
- **审计性质**：严格只读；未修改任何 `.cs`、`.ts`、`build.sh`、`.apk` 或其他审计文件

## 1. 批次总览

定位枚举依据 `HeroType`：`1=肉盾`、`2=战士`、`3=法师`、`4=辅助`。

| wID | 英雄名 | 英文代号 (`szEnName`) | 定位 | 是否有问题 | 最高严重度 |
| ---: | --- | --- | --- | --- | --- |
| 45 | 黑魔法之神 | `heiannvfashi` | 法师 (3) | 是 | P1 |
| 46 | 牛头人之神 | `niutourenzhishen` | 肉盾 (1) | 是 | P1 |
| 47 | 矮人之神 | `airenzhishen` | 战士 (2) | 是 | P1 |
| 48 | 双子座星皇 | `shuangzidoushi` | 战士 (2) | 是 | P1 |
| 49 | 处女座星皇 | `chunvzuoshengdoushi` | 法师 (3) | 否 | 正常 |
| 50 | 精灵王子 | `jinglingwangzi` | 战士 (2) | 是 | P1 |
| 51 | 智慧女神 | `zhihuinvshen` | 法师 (3) | 是 | P1 |
| 52 | 血刀酋长 | `xuedaoqiuzhang` | 战士 (2) | 是 | P1 |
| 53 | 偷心魅魔 | `yuwangnvshen` | 法师 (3) | 否 | 正常 |
| 54 | 灵狐公主 | `yuhu` | 战士 (2) | 是 | P1 |
| 55 | 海鲨之王 | `haishazhiwang` | 肉盾 (1) | 否 | 正常 |
| 56 | 堕落天使 | `duoluotianshi` | 法师 (3) | 是 | P1 |
| 57 | 科技之神 | `kejitianshi` | 法师 (3) | 是 | P1 |
| 58 | 太阳神 | `taiyangshen` | 法师 (3) | 是 | P1 |
| 59 | 海皇 | `bosaidong` | 战士 (2) | 是 | P1 |
| 60 | 七海之王 | `qihaizhiwang` | 法师 (3) | 是 | P1 |
| 61 | 超神小师妹 | `xiaoshimei` | 战士 (2) | 是 | P2 |
| 62 | 斯巴达之王 | `sibada` | 战士 (2) | 是 | P1 |

> 说明：本批未检出 `P0`（如无限晕眩/死循环 Buff 或 `<Transparent timeLen="0">` 除零导致必现崩溃/锁死）缺陷；`49 处女座星皇`、`53 偷心魅魔`、`55 海鲨之王` 经 8 维扫描与二次复核均无异常。

---

## 2. 缺陷详情与最小修复建议

### 2.1 [P1] `GetPositionRoleToward` `rotToHit=True` 朝向缺陷（维度 5）

- **54 灵狐公主 (`yuhu`)**
  - **证据**：`H_yuhu_skilla02_fire.bin` 中 `<GetPositionRoleToward ID="6">` 配置：
    - `target="Attacker"`，`deltaDist="80000"`，`frontOfHit="False"`，`backOfHit="True"`，**`rotToHit="True"`**。
  - **实战影响**：客户端已知引擎问题（`GetPositionRoleToward` 忽略 `rotToHit` 参数）会导致向后闪避落点后的朝向未按预期朝向目标，影响连续走 A 与指向技能衔接。
  - **最小修复建议**：若引擎侧修复 `GetPositionRoleToward::Execute` 尊重 `rotToHit`，可一次性覆盖本英雄及存量同缺陷英雄（如吞神/暗影）；若仅改配置，则在 `Teleport`/`Move` 节点后显式补设朝向。
  - **误报排除**：`59 海皇` 的 `haihuang_bosaidong_skilla01.bin` 与 `_bianti.bin` 中 `rotToHit="False"`，不触发此问题。

---

### 2.2 [P1] `SkillDesc.bDamageType` 与 `stDefaultPhase.astEffect[0].bDmgType` 错配（维度 4）

`0` 为物理，`1` 为法术。结算以 `astEffect[0].bDmgType` 为准，表头 `bDamageType` 错配会导致界面属性标签/穿透提示与真实结算类型不一致：

| wID | 英雄 | 技能 ID 与名称 | `SkillDesc.bDamageType` | `eff0.bDmgType` | 关键系数证据 (`phy / mag / sk / cri`) |
| ---: | --- | --- | ---: | ---: | --- |
| 45 | 黑魔法之神 | `1450000`–`1450001` 普攻 | 1 (法) | 0 (物) | `10000 / 0 / 0 / 0` |
| 46 | 牛头人之神 | `1460200`–`1460204` 战争践踏 | 1 (法) | 0 (物) | `4500 / 0 / 4500 / 1`（1–4 级 `3400 / 0 / 0 / 1`） |
| 47 | 矮人之神 | `1470200`–`1470204` 雷霆一击 | 1 (法) | 0 (物) | `6300 / 0 / 6300 / 1`（1–4 级 `4700 / 0 / 0 / 1`） |
| 48 | 双子座星皇 | `1480200`–`1480204` 光耀 | 1 (法) | 0 (物) | **0 级 `0 / 9000 / 9000 / 1`，1–4 级 `5400 / 0 / 0 / 1`（升级系数从法强切为物攻！）** |
| 48 | 双子座星皇 | `1481200`–`1481204` 黑雾 | 1 (法) | 0 (物) | `9000 / 0 / 9000 / 1`（1–4 级 `6300 / 0 / 0 / 1`） |
| 52 | 血刀酋长 | `1520300`–`1520302` 血刀风暴 | 1 (法) | 0 (物) | `5300 / 0 / 5300 / 1`（1–2 级 `3500 / 0 / 0 / 1`） |
| 54 | 灵狐公主 | `1540200`–`1540204` 闪避射击 | 1 (法) | 0 (物) | `6100 / 0 / 6100 / 1`（1–4 级 `6900 / 0 / 0 / 1`） |
| 58 | 太阳神 | `1581010`–`1581014` 点燃 | 0 (物) | 1 (法) | `0 / 1220 / 1220 / 1`（1–4 级 `0 / 760 / 0 / 1`） |
| 59 | 海皇 | `1590200`–`1590204` 海皇碎击 | 0 (物) | 1 (法) | `0 / 3500 / 7000 / 1`（1–4 级 `0 / 1800 / 0 / 1`） |
| 60 | 七海之王 | `1601020`–`1601022` 吞噬漩涡 | 0 (物) | 1 (法) | `0 / 850 / 1700 / 1`（1–2 级 `0 / 550 / 0 / 1`） |
| 62 | 斯巴达之王 | `1620100`–`1620104` 勇士之矛 | 1 (法) | 0 (物) | `2900 / 0 / 2900 / 0`（1–4 级 `2100 / 0 / 0 / 0`，**`iCriCoe=0` 允许技能暴击**） |
| 62 | 斯巴达之王 | `1620200`–`1620204` 无畏冲锋 | 1 (法) | 0 (物) | `9500 / 0 / 9500 / 1`（1–4 级 `6700 / 0 / 0 / 1`） |

- **重点风险**：
  1. `48 双子座星皇` 的 `光耀` 0 级（`1480200`）写为法强系数 `iMagicCoe=9000`，而升级项 `1480201..1480204` 全部写为物攻系数 `iPhyCoe=5400`，且 `eff0.bDmgType=0`，属明显配置表不一致。
  2. `62 斯巴达之王` 的 `勇士之矛`（`1620100..1620104`）同时具备 `skillDmg=1 / eff0Dmg=0` 与 `iCriCoe=0`（在 `DamageCalculator::CriRate` 中可触发暴击），若非原版有意允许暴击，建议复核。
- **最小修复建议**：统一 `SkillDesc.bDamageType` 与 `astEffect[0].bDmgType`；重点核对 `48` 号 `光耀` 升级项物法加成及 `62` 号 `勇士之矛` 是否保留暴击。

---

### 2.3 [P1] `NormalAttack` 静态前摇早于结束即出伤（维度 3）

以下 XML 均命中 `bDynamicQianyao="False"` 且 `mWaitTimeDamage < mWaitTimeQianYao`，在取消后摇/高频走 A 或被打断时存在出伤与动作/消耗状态脱节的风险：

- **48 双子座星皇 (`shuangzidoushi`)**：`h_shuangzizuo_normal_attack01.bin`（`2000 < 2330`，3 处）、`h_shuangzizuo_skill022.bin`（`0 < 5000`）。
- **50 精灵王子 (`jinglingwangzi`)**：`h_jinglingwangzi_normal_attack01.bin`（`2333 < 4000`，2 处）、`h_jinglingwangzi_normal_attack02.bin`（`2000 < 4000`）。
- **51 智慧女神 (`zhihuinvshen`)**：`H_zhihuinvshen_skilla03_fire.bin`（`0 < 3300`）。
- **52 血刀酋长 (`xuedaoqiuzhang`)**：`H_xuedaoqiuzhang_Attack01_fire.bin`（`1999 < 2998`）。
- **56 堕落天使 (`duoluotianshi`)**：`H_luxifa_skilla03_fire.bin`（`6000 < 10000`）。
- **57 科技之神 (`kejitianshi`)**：`h_kejitianshi_attack01_fire.bin`（`3330 < 3670`）。
- **60 七海之王 (`qihaizhiwang`)**：`h_qihaizhiwang_normal_attack01.bin`（`2000 < 3000`）。
- **62 斯巴达之王 (`sibada`)**：`h_sibada_skilla01_fire.bin`（`2000 < 8000`）。

- **最小修复建议**：联机回放与木桩测试中重点复测 `48`/`51`/`56`/`62` 几个 `mWaitTimeDamage` 与 `mWaitTimeQianYao` 差值最大的技能节点（尤其 `0 < 5000`、`0 < 3300`、`2000 < 8000`）；必要时开启 `bDynamicQianyao="True"` 或将 Buff 消耗绑定在发射事件之前。

---

### 2.4 [P2] SkillFlow `SetDirTransform` / `TeleportNode` 与皮肤槽位缺号（维度 2 / 5 / 7）

- **46 牛头人之神 (`niutourenzhishen`)**：`h_niutourenzhishen_skilla01_fire.bin` `<SetDirTransform ID="8">` 未显式配置 `mSetTypeParam="1"`（采用默认偏移语义，仅设 `startPoint="Attacker"`、`faceToPoint="Target"`、`setTo="effPos"`）。
- **61 超神小师妹 (`xiaoshimei`)**：`h_xiaoshimei_skilla03_fire.bin` `<SetDirTransform ID="8">` 未显式配置 `mSetTypeParam="1"`（`mOffset="0"`）。
- **56 堕落天使 (`duoluotianshi`)**：`H_luxifa_skilla02_fire.bin` `<TeleportNode ID="9">` 配置 `setRot="True"`、`mTargetNameIsActor="False"`（瞬移至坐标变量 `Target`），建议在贴墙与高延迟联机场景确认落点修正。
- **60 七海之王 (`qihaizhiwang`)**：`h_qihaizhiwang_skill021_fire.bin` `<TeleportNode ID="5">` 配置 `setRot="True"`，缺少显式 `mTargetNameIsActor` 字段（依赖引擎默认 `false`）。
- **58 太阳神 (`taiyangshen`)**：`HeroDesc.astSkinList` 配置 `[10581, 10582, 10583, 10584, 10585]`，但 `HeroSkinDesc.bin` 仅存在 `10581`、`10583`，**中间跳空缺失 `10582`**。
- **59 海皇 (`bosaidong`)**：`HeroSkinDesc.bin` 仅存在默认皮肤 `1059`，无任何非默认皮肤（5 个槽位 `10591..10595` 均为空）。

---

## 3. 已通过（零缺陷 / 已排除误报）维度

- **维度 1（Buff 无限触发 / 异常硬控）**：扫描 `BuffDesc.bin` 共 1,842 条记录（`chRemovecnt` 偏移 `5568` 已核验有 319 条非零记录），第 2/4 批关联 Buff **0 命中** `chRemovecnt == 0` 且 `bTrigger ∈ {16, 41}` 且 `iTriggerParam1 == 0` 的无限触发死循环配置。
- **维度 5（`<Transparent timeLen="0">` 除零）**：18 位英雄全部 SkillFlow XML **0 命中**。
- **维度 6（克隆模式 `1914` / `SelfVarMgr` / `InputMoveHooker`）**：18 位英雄全部 SkillFlow XML **0 命中** `ModifyVar*` 或 `InputMoveHooker`。
- **维度 7（`PVPShopRecommendDesc` 推荐出装 / AI 射程）**：
  - 全表 `wHeroID` 分布为 `{0: 72, 41: 18, 59: 18, 67: 18}`，除 `59 海皇` 拥有 18 条专属推荐外，其余 17 位英雄统一使用 `wHeroID=0` 通用配置（非漏配）。
  - 18 位英雄均未出现 `普攻 iDist > 最大技能 iDist` 的通用 AI `1000` 无法释放技能问题。
- **维度 8（`wemoba-lan/client-patch/` 只读兼容性）**：全文检索全部 10 个 `.cs` 补丁文件，**无针对 45–62 号英雄战斗技能/Buff 的误伤 Patch**。唯一命名命中位于 `patcher/WemobaPatcher.cs:1555-1609` 与 `runtime/LanHooks.cs:1070`，均用于封印新手引导 UI（`XiaoShiMeiPromptTaskManager` / `XiaoShiMeiPromptTaskCtrl` / `XiaoShiMeiDialogGuide` / `XiaoShiMeiGuide`），不影响 `61 超神小师妹` 的局内战斗逻辑。
