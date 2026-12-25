# 联机版综合 Bug 排查与合入备忘录（2026-12-25）

> **交接说明**：本文档仅沉淀本轮 100% 实证定位的根因与可直接落地的修复方案，**本会话未修改任何业务代码/脚本**，供合入对话按分层清单直接合入。
>
> **严守红线**：
> 1. 所有注入 `Assembly-CSharp.dll` 的 hook 必须为 `public static` 且 **零泛型 `MethodSpec`**（Mono 2.0 Gate 1c）。
> 2. 若在 `WemobaPatcher.cs` 中新提权（`private/protected -> public`）任何 `MonoBehaviour`/`ScriptableObject` 非 `[SerializeField]` 字段，**必须**同步设置 `fd.IsNotSerialized = true` 并通过 `--verify-notserialized`。
> 3. 移动与战斗逻辑（`WemobaLanDeterministicMoveAgent`、`MobaSkill`、`SNAttack`、`AISystem`）必须 **100% 帧同步确定性**（纯 D4 整数或全端同帧逻辑，禁止混入 `Time.deltaTime`/本机渲染状态）。
> 4. 注意 `MobaSkill::PlaySkill` 在 `WemobaPatcher.cs:4639-4705` 已有 `#90 吞神童子` 的 `TriggerSkillCasting` 补丁，新补丁不要破坏其指令窗口。

---

## 总览表：分层合入清单

| 编号 | 玩家反馈 / 现象 | 交付层级 | 涉及文件 | 协议/服务端改动 |
|---|---|---|---|---|
| **#1** | 野怪抽搐 + 兵线/人机/野怪卡在原地走动却走不动（图 `04`） | **热更 (`WemobaLanRuntime.dll`)** | `WemobaLanDeterministicMoveAgent.cs` | 无 |
| **#2** | 切敌还是老样子（三键快点切不动 + 手动锁人被普攻拉回小兵） | **热更 (`WemobaLanRuntime.dll`)**<br>（可选基包补 `Mediator::UpdownLock`） | `LanHooks.cs`<br>（可选 `WemobaPatcher.cs`） | 无 |
| **#3** | 商店面板鞋子放后面格子不能升级高级鞋 + 双击购买有时失灵（图 `03-2`） | **热更立即可修** + **基包彻底封口** | 热更：`LanHooks.cs`<br>基包：`WemobaPatcher.cs` + `LanHooks.cs` | 无 |
| **#4** | 召唤师技能「金身 (`24000009`)」选人页缺失与联机同步白名单拦截 | **热更 + 基包**（缺一不可） | 热更：`WemobaLanSession.cs`<br>基包：`WemobaPatcher.cs` | 无（`100+idx0*10+idx1` 已兼容 `0..9`） |
| **#5** | 小丑傀儡师 (`#98`) 普攻有时没反应，火力全开尤甚（图 `03-1`） | **基包 (`WemobaPatcher.cs` + `WemobaHeroFixes.cs`)** | `WemobaPatcher.cs`、`WemobaHeroFixes.cs` | 无 |
| **#6** | 盖伦 (`#41`) 转圈圈状态下点燃按不动，技能结束才行（图 `04-3`） | **基包 (`WemobaPatcher.cs` + `WemobaHeroFixes.cs`)** | `WemobaPatcher.cs`、`WemobaHeroFixes.cs` | 无 |
| **#7** | 大龙小龙位置颠倒（图 `03-3`） | **非 Bug（无需改代码）** | 二进制刷怪表已核验 | 无 |

---

## #1 野怪抽搐 & 兵线/人机/野怪卡在原地走动却走不动

### 1.1 根因实证（两处独立根因）

#### 根因 1A：`RunByPath` 的严格 `< 0.5f` 到达判定 vs `WemobaLanDeterministicMoveAgent` 停在 `>= 0.5000f` 导致永久原地踏步死锁
- **`Moba.Move.RunMethod/RunByPath.cs:102, 120-125`**：
  - 寻路调用 `mDriver.RunToTarget(mTargetPos, 0.5f)`（传入 `minDistD4 = 5000`）。
  - 每帧检查到达条件是**严格小于**：`if (PathMgr.CalcDistance(actorPos, mTargetPos) < 0.5f)` 才触发 `OnPathFinished()` -> `logicMovement.SetStand()`。
- **`client-patch/runtime/WemobaLanDeterministicMoveAgent.cs:712, 1020-1035, 1174`**：
  - `TrySetTargetLogic` (`L712`)：`if (distSq <= minDistD4 * minDistD4)` 直接 `_isStopped = true;`。
  - `FrameTickUpdate` (`L1020-1035`)：计算 `maxMoveD4 = totalRemD4 - _minDistD4`，走完后精确停在 `totalRemD4 == 5000`（`0.5000f`），遇到折线拐角或整数向下取整甚至 `>= 0.5001f`，随即设 `_isStopped = true;`。
  - **死锁结果**：`PathMgr.CalcDistance(...) < 0.5f` **永远为 `false`**！
    - **野怪回巢**（`BevActionBackSpawn.cs:19-28` -> `MoveByPath([spwanPos], OnLeaveFinished)`）：停在距出生点 `0.5m` 处，永远不触发 `OnLeaveFinished()`，一直保持 `ActorStateId.Running` 原地跑动且 `EnableVisual(false)` 锁死。
    - **兵线与人机**（`BevActionSeekPath.cs` / `BevActionFollowTarget.cs` -> `RunByPath`）：停在路点 `0.5m` 处，同样永远停留在 `Running` 原地踏步。
- **离网（Off-Mesh）缺自救**：
  - 原版 `AMAgentByMesh.cs:232-240` 在寻路前有 `if (!IsActorInMesh()) DoObstructAvoid();`，而 `WemobaLanDeterministicMoveAgent` 在 `srcLogic` 被击退/挤出 NavMesh 且 `CalculatePath` 失败时，落入 `L834-872` 的 `NavMesh.Raycast` 兜底，直接得到 `fallbackEnd == srcLogic` -> `_isStopped = true` 而 AI 停在 `Running`。

#### 根因 1B：野怪追击 5Hz 视觉瞬移抽搐
- **`Moba/BevActionSeekTarget.cs:13, 44, 48-51`**：追击节点内置 `m_Inter = 200ms`（每 3 个逻辑帧重入一次）。每次重入先调 `RunToPositon.OnExit()` -> **`WemobaLanDeterministicMoveAgent.StopMove()` (`L622-648`)**。
- `StopMove()` 无条件置 `_visualGlideActive = false` 并执行 `trans.position = logicFloat` 硬瞬移。因为平滑插值 `_visualPos` 落后逻辑位置最多 1 个逻辑步，每 `200ms` 就被强制向前/向后拉扯一次，视觉表现为高频 **5Hz 抽搐**。

### 1.2 推荐修复方案（纯热更：`WemobaLanDeterministicMoveAgent.cs`）

> 全部逻辑 100% 确定性（D4 整数），仅改变平滑停步表现不改逻辑真值。

1. **修复 `< 0.5f` 停步死锁（留出确定性余量 `effMinDistD4`）**：
   - 在 `WemobaLanDeterministicMoveAgent` 中新增纯整数辅助方法：
     ```csharp
     private static int ComputeEffectiveStopDistD4(int requestedMinDistD4)
     {
         // RunByPath checks strictly `CalcDistance < 0.5f` (5000 D4) to fire OnPathFinished().
         // Subtract a deterministic clearance so arriving at effMinDistD4 guarantees strict `<`.
         if (requestedMinDistD4 <= 0) return 0;
         if (requestedMinDistD4 > 1500) return requestedMinDistD4 - 800; // 0.50m -> 0.42m
         return Math.Max(0, requestedMinDistD4 - 300);
     }
     ```
   - 在 `TrySetTargetLogic`：
     - 保存原始请求值 `_lastRequestedMinDistD4 = minDistD4;`（用于路径复用判断 `L703`）。
     - 实际停止阈值 `_minDistD4 = ComputeEffectiveStopDistD4(minDistD4);`，并在 `L712` 的直达提前判断中也使用 `int effMinDistD4 = ComputeEffectiveStopDistD4(minDistD4);`（注意：`L993` 重规划时传入 `_lastRequestedMinDistD4` 而不是已扣减的 `_minDistD4`，避免二次扣减！）。
2. **修复离网/贴墙零长度兜底**：
   - 在 `TrySetTargetLogic` `L784-798`（`NavMesh.SamplePosition(srcVec, out hitSrc, 6.0f, -1)` 成功分支）：
     - 若 `snappedSrc` 与 `srcLogic` 距离 `> 0`，在构造 `_pathCorners` 时将 `LogicVector3.FromFloat(hitSrc.position)` 保留为 `_pathCorners[1]`（`corners[0]` 不要被无条件覆写成 `srcLogic` 丢掉拉回网格的过渡段，改为 `_pathCorners[0] = srcLogic; _pathCorners[1..]` 依次塞入 `corners`）。
   - 在 `L834-872` `Raycast` 兜底段：若 `fallbackEnd == srcLogic` 且 `NavMesh.SamplePosition(srcVec, out hitSrc, 6.0f, -1)` 命中有效网格点 `snappedSrc != srcLogic`，则优先以 `snappedSrc` 作为 `fallbackEnd` 把单位拉回可行走网格，避免原地僵死。
3. **消除 `StopMove()` 200ms 视觉瞬移抽搐**：
   - 修改 `StopMove()` (`L622-648`)：当单位存活且 `IsEnable()`，并且 `(_currLogicPos.ToFloat() - _visualPos).sqrMagnitude <= 1.0f`（距离逻辑真值 `<= 1.0m`）时：
     - **不要**清 `_visualGlideActive = false`，也**不要**立刻 `trans.position = logicFloat`！
     - 保持 `_isStopped = true` 并更新 `_currLogicPos = lt.position`，让现有的 `Update()` (`L1214-1231`：`if (distSq <= 0.000025f && _isStopped) _visualGlideActive = false;`) 在 1~2 渲染帧内自然滑完最后几厘米。
     - 仅在 `!IsEnable()` / 单位死亡 / `!_hasVisualState` / 偏移 `> 1.0m` 时立即硬同步 `trans.position`。

---

## #2 切敌还是老样子

### 2.1 根因实证（三处叠加）

1. **根因 2A（主因 — 三键模式 0.55s 防误触反锁死了正常切敌）**：
   - **`LanHooks.cs:3816-3831` (`LockHero`)** 与 **`LanHooks.cs:3916-3937` (`LockDogFace`)**：
     ```csharp
     bool keepRapidThreeBtnHero = isThreeBtnStyle &&
         _lastThreeBtnTapType == 1 && (nowTap1 - _lastThreeBtnTapTime) <= 0.55f &&
         anchorHeroId > 0;
     ```
     在三键模式（推塔/补刀/攻击三键，`btnSwitchStyle == 1`）下，玩家在 `0.55s` 内连按「切英雄」或「切小兵」按钮，会直接强行把 `chosen = anchorHero / anchorDf` 锁回**当前目标**，根本不进 `PickNextUnvisitedTarget`，导致团战/对线快速切敌完全没反应！
2. **根因 2B（主因 — `LockAny` 普攻只保留 `atkRange + 3.0m` 的显式锁敌）**：
   - **`LanHooks.cs:4018` (`Target-Switch D2`)**：
     ```csharp
     bool keepExplicitShortChase = isExplicitUserTarget && curAimDist <= Math.Min(maxLockRange, atkRange + 30000);
     ```
     近战英雄 `atkRange ≈ 2.0m`，`atkRange + 3.0m = 5.0m`。玩家在视野内（6~12m）手动切到敌方英雄后点普攻追击，立刻因超过 `5.0m` 被 `LockAny` 丢弃并强行拉回身旁小兵/野怪，体感上「刚切完敌方英雄，一按普攻又切回小兵了」。
3. **根因 2C（次因 — 开启自动施法时 `Mediator::UpdownLock` 直接吞掉切敌输入）**：
   - **`ref-decompiled-cs/Assembly-CSharp/Mediator.cs:148-165`**：`if (SkillHandlerMgr.Instance.isAutoCast) return;` 会在 `CreateLockInput` 调用前直接拦死上下滑切敌与三键英雄/小兵按钮。

### 2.2 推荐修复方案

1. **热更（`LanHooks.cs`）**：
   - **`LockHero` (`L3816-3831`) & `LockDogFace` (`L3916-3937`)**：
     - 仅在候选池只有一个有效目标（`_lockCandidateScratch.Count <= 1`）时才保底复用 `anchor`，或者直接移除 `keepRapidThreeBtnHero` / `keepRapidThreeBtnDf`——只要有 `>= 2` 个目标，每次点击英雄/小兵键都**必走 `PickNextUnvisitedTarget` 稳定轮切**！
   - **`LockAny` (`L4018`)**：
     - 放宽玩家显式锁敌（`_explicitUserLockedTargetId`）的追击容忍距离，例如：
       ```csharp
       int explicitChaseLimit = Math.Min(maxLockRange, Math.Max(atkRange + 80000, 110000)); // 至少 11m 或 atkRange + 8m，且不超过视野上限
       bool keepExplicitShortChase = isExplicitUserTarget && curAimDist <= explicitChaseLimit;
       ```
     - 这样既不会跨半张图（25m）无脑越塔死锁，又能保证视野内 6~11m 切敌后按普攻稳定追击不丢目标。
2. **基包可选增强（`WemobaPatcher.cs`）**：
   - 如需在开启自动施法辅助时也支持手动切敌，可放宽 `Mediator::UpdownLock(UpDownLock.Direct)` 对 `isAutoCast` 的早退条件（或仅在 `isBtnSwitch` 按钮模式下放行）。

---

## #3 商店面板「鞋子放后面格子不能升级高级鞋」& 双击购买失灵（图 `03-2`）

### 3.1 根因实证（两件事是**同一个 Bug**！）

#### 根因 3A（主因 — `ShopingSelectItemHandler::ClearSelShopItem` 漏清空 `lstSelShopItem`）
- **`ref-decompiled-cs/Assembly-CSharp/Moba/GameShopingPanelCtrl.cs:105-177`**：
  - 原版 `ClearSelArmItem()` 写反了，误清了 `lstSelShopItem = null`（本来该清 `lstSelArmItem`）。
  - 原版 `ClearSelShopItem()` (`L169-177`) 只清了 `selShopItem = null; selectShopingItemPos = -1;`，**漏写了 `lstSelShopItem = null;`！**
  - 我们此前的 `LanHooks.cs:5605-5625` (`InterceptClearSelArmItem`) 修好了 `ClearSelArmItem()` 使其正确清理 `lstSelArmItem = null`，结果导致**全游戏再也没有任何地方会把 `lstSelShopItem` 置 `null`！**
- **精确复现链路（同时命中“鞋子买在后面格子升不了高级鞋”与“图 03-2 双击购买失灵，得点一下其它装备才行”）**：
  1. 商店面板 `ShopInGamePanel1` 固定为 3 列 × 15 行（45 格，第 3 列高级装的 `Pos` 依次为 `2, 5, 8, 11, 14, ...`）。
  2. 玩家前期先买了一件 3 级输出/防御大件（占第 1+ 格，点击时 `lstSelShopItem.Pos` 被设为 `2 / 5 / 8 / 11 / 14` 之一）。购买成功后 `RefreshLocalShopAndQuickItems` -> `ClearShopSelectionAndDetail` -> `ClearAllSelItem()` 将 `selShopItem` 置 `null`，但 **`lstSelShopItem` 仍残留着刚才那个 `Pos`！**
  3. 之后玩家切到「移动」页签买了草鞋/2 级鞋，或者点击底部已购装备栏里的鞋子（`SelectArmListPos` -> 调 `ClearSelShopItem()`，依然不清 `lstSelShopItem`！），再去单击或双击第 3 列同 `Pos` 的高级鞋（`1407=Pos2`、`1409=Pos5`、`1406=Pos8`、`1408=Pos11`、`1411=Pos14`），或者在任意页签连续双击同一格位购买：
  4. `SelectShopingPos(pos, shopItem)` (`GameShopingPanelCtrl.cs:117`) 执行判断：
     ```csharp
     if (!(shopItem != null) || !(lstSelShopItem != null) || lstSelShopItem.Pos != shopItem.Pos)
     ```
     **条件为 `false`！整段选中逻辑被直接跳过！**
  5. 结果：`selShopItem` 保持 `null`，右侧详情与购买按钮出不来；双击触发 `_Buy()` 时 `GetSelShopItemId()` 返回 `0u` 静默无响应——**必须先点一下别的格位装备改写 `lstSelShopItem.Pos`，才能买回来！**

#### 根因 3B（配表/快捷购买补充问题）
- **`PVPArmDesc.json`**：`1411 / 5411 / 6411`（`重甲战靴-统帅`）的 `iQuality` 配成了 **`2`**（与前置 2 级鞋 `1410 重甲战靴` 相同，而其余 4 双 3 级鞋 `1406..1409` 全是 `3`），导致 `ArmRecommendRule.cs:402-415`（`armQuality2 >= armQuality`）永久屏蔽它的快捷升级推荐。
- **附注（装备栏 6/6 满格跨分支升鞋）**：`BattleInfo.cs:714-756` (`BuyArm`) 本身无「鞋子必须在第 0 格」限制；但如果装备栏已 6/6 满格且身上是分支 A 的 2 级鞋（如 `1403 敏捷长靴`），直接点分支 B 的 3 级鞋（如 `1406 巫师长靴-狂暴`）会因 `HasAnyMaterial == false` 被原生拦为「装备栏已满」（需买同分支 3 级鞋）。

### 3.2 推荐修复方案

1. **热更立即可修（`LanHooks.cs:5627-5660`）**：
   - `ClearShopSelectionAndDetail(GameShopingPanelCtrl shop)`：调用 `ClearAllSelItem()` 后显式补清 `shop.selHandler.lstSelShopItem = null;`：
     ```csharp
     if (shop.selHandler != null)
     {
         shop.selHandler.ClearAllSelItem();
         shop.selHandler.lstSelShopItem = null;
         shop.selHandler.selShopItem = null;
         shop.selHandler.selectShopingItemPos = -1;
     }
     ```
   - `OnPreDoubleClickShopItem(GameShopingPanelCtrl shop, ShopingItem item)`：调用 `SelectShopingPos` 前，如果 `selShopItem == null` 或 `selShopItem != item`，先置 `shop.selHandler.lstSelShopItem = null;` 强制允许选中：
     ```csharp
     if (shop.selHandler.selShopItem == null || shop.selHandler.selShopItem != item)
     {
         shop.selHandler.lstSelShopItem = null;
     }
     shop.selHandler.SelectShopingPos(item.Pos, item);
     ```
2. **基包彻底封口（`WemobaPatcher.cs` + `LanHooks.cs`）**：
   - 参考 `WemobaPatcher.cs:1674-1677` 对 `ShopingSelectItemHandler::ClearSelArmItem` 的拦截方式，对同类的 **`ClearSelShopItem()`** 注入 `LanHooks.InterceptClearSelShopItem(GameShopingPanelCtrl.ShopingSelectItemHandler handler)`，完整执行：
     ```csharp
     public static bool InterceptClearSelShopItem(GameShopingPanelCtrl.ShopingSelectItemHandler handler)
     {
         if (handler == null) return true;
         try
         {
             if (handler.lstSelShopItem != null)
             {
                 handler.lstSelShopItem.OnDesel();
                 if (handler.deselShopItemFunc != null)
                 {
                     handler.deselShopItemFunc(handler.lstSelShopItem);
                 }
                 handler.lstSelShopItem = null;
             }
             handler.selShopItem = null;
             handler.selectShopingItemPos = -1;
         }
         catch { }
         return true;
     }
     ```
     彻底封死切页签、点底部装备栏 `SelectArmListPos` 等一切调用路径。
   - **可选配表逻辑兜底（基包）**：在 `ArmDataBase::GetArmQuality(uint)` 对 `1411 / 5411 / 6411` 返回 `3`，顺手修好「重甲战靴-统帅」快捷栏不推荐升级。

---

## #4 召唤师技能「金身 (`24000009`)」

### 4.1 核验结论
- **美术、技能流、配表、无敌同步链路 100% 齐全**：
  - `SummonerSkillDesc.json` 含 `24000009`（金身，CD 90s，`Skill10_1` / `Skill10_2`）；`SkillDesc` 含 `9000011`（`iCapIndex=58100`，满足 `IsSummonerSkill` `[58000..61000]`）；`BuffDesc` 含 `30000017`（2.5s `BET_WUDI_EFFECT(74)` + `BET_DIZZY(45)`）。
  - APK 内 `assets/Res/Skill10_1.bytes`、`Skill10_2.bytes`、skillflow 中的 `SummonerSkill_jinshen` & `SummonerSkill_jinshen_buff`（`Prefab/DLDEffect/goldenbuff`）全部存在；选人弹窗 `PVPTalentSkillTips` 预制体自带 12 个格子（`01..12`）。
  - `WuDiMgr::Enter` 已有联机对称脱锁 hook（`LanHooks.cs:2453` `InterceptClearAimAllOnline`）。
- **实际只有 2 处硬编码白名单截断了 `24000009`**：
  1. **基包 `TalentSkillMgr.cs:27` (`get_PlayerTalentSkillList`)**：写死 `for (int i = 0; i < 9; i++)`（只塞 `24000000..24000008`），导致选人界面压根不显示第 10 个技能「金身」（大厅备战页读全表所以能看到）。
  2. **热更 `WemobaLanSession.cs:260-299`**：`IsValidSummonerSkillRoleId` 写死 `<= 24000008`，`UnpackSummonerSkills` 写死 `idx0 > 8` / `idx1 > 8`（会把 `idx=9` 重置成 `0` 闪现）。

### 4.2 推荐修复方案

1. **热更（`WemobaLanSession.cs:260-305`）**：
   - `IsValidSummonerSkillRoleId`: `return roleId >= 24000000 && roleId <= 24000009;`
   - `UnpackSummonerSkills`:
     - `if (idx0 < 0 || idx0 > 9) idx0 = 0;`
     - `if (idx1 < 0 || idx1 > 9 || idx1 == idx0) idx1 = (idx0 == 0) ? 1 : 0;`
     - 兼容分支 `if (packed >= 1 && packed <= 10)` -> `int idx0 = (packed - 1) % 10;`
   - 无需改协议或 `room_manager.ts`（`100 + idx0 * 10 + idx1` 当 `idx ∈ [0..9]` 时恰在 `[100..199]`）。
2. **基包（`WemobaPatcher.cs`）**：
   - Patch `TalentSkillMgr::get_PlayerTalentSkillList`：将循环上限指令 `ldc.i4.s 9`（或 `ldc.i4 9`）改为 `ldc.i4.s 10`（建议严格断言恰好命中 1 处 `9`，避免误改）。

---

## #5 小丑傀儡师 (`#98`) 普攻有时没反应（火力全开尤甚，图 `03-1`）

### 5.1 根因实证（抓到原版引擎级致命 Bug！）

#### 根因 5A（主因 — 二技能 `QianYao=0` 导致 `mCommCD` 被永久锁死 3.0 秒！）
- 已解包 `assets/Res/skillflow.bytes` -> `kuileishi_skill02_fire`（二技能「瞬息移动」`1980201..1980204`）：
  - `Node[18]` (`<NormalAttack>`) 配置为 **`mWaitTimeQianYao = 0, mWaitTimeDamage = 0, mWaitTimeFinish = 0`**。
- 对照 **`Moba.Skill/MobaSkill.cs:617-631`** 执行时序：
  1. `L617`：`ParseAndPlaySkillFlowByLowerName(...)` 同步启动 `Node[18]` -> `SNAttack.OnStart()` -> `LogicCheck()`。因为 `mTimePassed (0) >= mWaitTimeQianYao (0)`，**在 `ParseAndPlaySkillFlowByLowerName` 返回之前**就立刻触发了 `LogicEnterQiaoYao()` -> `OnFinishQianYao()` -> **`mCommCD.ClearCD()`**！
  2. `L630`：紧接着返回后，`PlaySkill` 无脑执行 **`owner.battleActor.mCommCD.SetCD(skillData.iCapIndex)`（`capIndex = 20`）**！
  3. 之后 `OnFinishQianYao()` 再也不会触发！而 `Moba.CommCD/CommCD.cs:20` 的兜底超时是 `mMaxTick = 3 * 15 = 45` 帧（**整整 3.0 秒**），且 `IsInCDByCapIndex(0)` 只要 `mCapindex (20) >= 10` 就返回 `true`！
  4. **恶果**：小丑**每次用二技能**，接下来 **3.0 秒内所有普攻全被 `MobaSkill::CanCast()` (`MobaSkill.cs:533`) 直接拒绝！** 火力全开（1913）里二技能 CD 极短高频连放，导致普攻频繁完全按不出来！（同时所有 `QianYao == 0` 的瞬发技能都会触发同类 Bug。）

#### 根因 5B（次因 — 普攻 XML `mWaitTimeDamage < mWaitTimeQianYao`）
- 解包 `kuileishi_Attack01_fire` 发现：`Node[9]`（`attack03`）和 `Node[10]`（`attack02`）配成了 **`mWaitTimeDamage = 2000 < mWaitTimeQianYao = 3000`**（且 `mWaitTimeFinish = 12000 > iCoolDown = 10000`），导致 50% 普攻在 `0.2s` 飞镖已出手，但前摇/`mCommCD` 要锁到 `0.3s` 才释放，攻速高时走 A / 续 A 卡手。
- （顺带记录：`Node[5]` 特效路径漏了目录段 `Prefab/DLDEffect/kuileishi_attack01_fire`，正确前缀为 `Prefab/DLDEffect/kuileishi/Effect/...`，仅影响视觉不影响伤害。）

### 5.2 推荐修复方案（基包：`WemobaPatcher.cs` + `WemobaHeroFixes.cs`）

1. **全局根治 `QianYao == 0` 先清后置 `mCommCD` 死锁（`MobaSkill::PlaySkill`）**：
   - **最佳方案（最稳妥、不干扰 `WemobaPatcher.cs:4639-4705` 的 `TriggerSkillCasting` 补丁）**：
     - 在 `MobaSkill::PlaySkill` 中定位 `L617` 调用 `ParseAndPlaySkillFlowByLowerName` **之前**，插入：
       ```csharp
       // Call static helper before ParseAndPlaySkillFlowByLowerName:
       WemobaHeroFixes.OnBeforeParseAndPlaySkillFlow(this);
       ```
       其内部直接执行 `owner.battleActor.mCommCD.SetCD(skillData.iCapIndex);`（判空保护）。
     - 定位 `L630` 原来的 `owner.battleActor.mCommCD.SetCD(skillData.iCapIndex)` 调用，将其替换为空操作（或改为调用 `WemobaHeroFixes.OnPostPlaySkillCommCD(this, flow)`：若 `!flow.IsValid()` 则调 `ClearCD()`；若 `flow.IsValid()` 则**不再重复 `SetCD`**，因为前置已经设好且 `QianYao==0` 的同步 `ClearCD()` 已经正确生效！）。
     - **语义等价性核验**：
       - 普通技能（`QianYao > 0`）：先 `SetCD`，flow 播到 `QianYao` 时刻再 `ClearCD()`，与原版完全等价。
       - 瞬发技能（`QianYao == 0`，如小丑 2 技能）：先 `SetCD`，随后同步 `OnStart() -> LogicCheck() -> LogicEnterQiaoYao() -> ClearCD()` 立刻解除公共 CD，**零锁死**！
       - `flow` 加载失败（`!flow.IsValid()`）：原有的 `else { owner.battleActor.OnFinishQianYao(...); }` 已会调 `ClearCD()`，双保险。
2. **修复普攻 `mWaitTimeDamage < mWaitTimeQianYao` 卡手（`SNAttack::LogicEnterDamage`）**：
   - 在 `SNAttack::LogicEnterDamage` 尾部（或 hook `WemobaHeroFixes.OnSNAttackEnterDamage(SNAttack node)`），当 `node.owner != null && node.owner.skillData != null && node.owner.skillData.iCapIndex < 10 && node.mWaitTimeDamage < node.mWaitTimeQianYao` 时，调用 `node.LogicEnterQiaoYao()`（需提权为 `public`；注意 `LogicEnterQiaoYao` 自带 `if (!bEnterQiaoYao)` 幂等保护，且不涉及序列化字段）。

---

## #6 盖伦 (`#41`) 转圈圈状态下点燃按不动（图 `04-3`）

### 6.1 根因实证（两层拦截）
1. **UI/预检层 (`MobaSkill.cs:1553` -> `SelfCantCastNode.cs:27-37`)**：
   - 盖伦转圈圈（`RunAttack`）挂了 `SelfCantCastNode`（`canCastQianYaoSkill == false`），而点燃（`9000007`）`StatusChange == 0`，导致 `CanCastSkillEx` 返回 `false`，按钮呈不可点/拦截态。
2. **逻辑指令层 (`AISystem.cs:435, 542-549`)**：
   - 治疗/疾跑/屏障等 `IsDirectCast()` 召唤师技能在 `AISystem::CmdPre` (`L378-405`) 就直接走了 `bIsSetAttackState = false` 施放，绕过了 `CheckStateCanCaset()` 且不打断转圈。
   - **点燃 (`9000007`) / 虚弱 (`9000008`) / 惩戒 (`9000009`)** 属于单体指向技能（非 `IsDirectCast()`），掉进 `CmdSkill` (`L435`)，被 `CheckStateCanCaset()`（`if (stateId == ActorStateId.RunAttack) return false;`）直接静默吞掉！

### 6.2 推荐修复方案（基包：`WemobaPatcher.cs` + `WemobaHeroFixes.cs`）
1. **`SelfCantCastNode::CanCastSkillEx(MobaSkillData data)`**：
   - 开头注入前置检查：若 `data != null && CapIndexCheck.IsSummonerSkill(data.iCapIndex)`，直接返回 `true`（允许转圈等移动施法期间按下召唤师技能）。
2. **`AISystem::CmdPre(BattleInput input)` (`AISystem.cs:378` 附近)**：
   - 当 `m_Owner.actorInfo.behavior.logicMovement.state.stateId == ActorStateId.RunAttack` 且 `mobaSkill != null && CapIndexCheck.IsSummonerSkill(mobaSkill.skillData.iCapIndex)` 且 `!mobaSkill.IsDirectCast()` 时，交由 `WemobaHeroFixes.TryCastSummonerSkillDuringRunAttack(AISystem ai, BattleInput input, MobaSkill mobaSkill)` 直接选定当前有效射程内目标并以 `bIsSetAttackState = false` 调用 `mobaSkill.CastSkill(param)`，并返回 `false` 消费该指令。
   - **效果**：盖伦转圈圈期间可以直接对射程内敌方英雄放点燃/虚弱/惩戒，且**不会打断转圈动画与伤害**！

---

## #7 大龙小龙位置颠倒（图 `03-3`）— 核验为非 Bug

已直接解析 `game-adventure-v55-merged-a16.apk` 全部二进制刷怪配置（`moba/spawner/1902`、`moba/spawner/1913`、`moba/map/moba3_new/spawner*`、`moba/map/moba5/spawner*`）：
- **烈焰巨龙（小龙，ID `2535 / 2732`）**：固定位于逻辑坐标 `(1436017, 1146384)`（蓝方视角右下河道）。
- **黑天魔王（大龙，ID `2536 / 2733`）**：固定位于逻辑坐标 `(1532014, 2012784)`（蓝方视角左上河道）。
- 1902 标准 5v5 与 1913 火力全开坐标完全一致，无颠倒；玩家处红方时视角 180° 旋转，大龙在右下、小龙在左上，属 MOBA 正常对称视角。

---

## 合入与构建自检清单（供合入对话使用）

1. **热更包（可优先发热更 DLL 验证 #1/#2/#3/#4-Session）**：
   - `WemobaLanDeterministicMoveAgent.cs`（#1）
   - `LanHooks.cs`（#2 切敌 + #3 `ClearShopSelectionAndDetail` / `OnPreDoubleClickShopItem`）
   - `WemobaLanSession.cs`（#4 `IsValidSummonerSkillRoleId` + `UnpackSummonerSkills`）
2. **基包（v10 `WemobaPatcher.cs` + `WemobaLanRuntime.dll`）**：
   - `TalentSkillMgr::get_PlayerTalentSkillList` (`9 -> 10`，#4)
   - `ShopingSelectItemHandler::ClearSelShopItem` -> `LanHooks.InterceptClearSelShopItem`（#3 彻底封口）+ 可选 `ArmDataBase::GetArmQuality` (`1411/5411/6411 -> 3`)
   - `MobaSkill::PlaySkill`（前置 `SetCD` 避开 `WemobaPatcher.cs:4639-4705` 的 `TriggerSkillCasting` 区块）+ `SNAttack::LogicEnterDamage`（#5）
   - `SelfCantCastNode::CanCastSkillEx` + `AISystem::CmdPre`（#6）
   - （可选）`Mediator::UpdownLock`（#2 自动施法下放行手动切敌）
3. **构建与门禁验证**：
   - 执行 `client-patch/build.sh` 编译 `WemobaLanRuntime.dll` 与 `WemobaPatcher.exe`。
   - 跑 `--verify-notserialized` 确认零 Unity 序列化布局破坏。
   - 核对新增 hook 均为 `public static`、无泛型 `MethodSpec`（Mono 2.0 Gate 1c）。
