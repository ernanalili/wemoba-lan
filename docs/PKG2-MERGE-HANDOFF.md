# 包 2（阶段 B）待合入交接备忘（供包 1 会话收尾合并）

> 记录时间：2026-12-25 09:41  
> 状态：**已全部实现、通过全部 5 道静态门禁 + SmartAiV2 零浮点审计并本地提交**，等待包 1 会话收尾后统一合入 `feat/stage-b-unified` 打 `v10` 底包。

---

## 1. Git 分支、提交与独立产物位置

- **待合入分支**：`feat/pkg2-stage-b-full`
- **提交哈希**：`541b5d882b759d66e3268affbc17655eb807646b`（基于 `1a574b7`）
- **独立 worktree 目录**：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan-pkg2`
- **已验证签名 APK（可随时单独试玩）**：
  - `/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan-pkg2/client-patch/out/wemoba-lan-pkg2-stageB-signed.apk`（`648 MB`，`HD_MAP_MODE=orig`）
  - SHA-256：`34fe7ff5a7920447a91484ceee05252975002f72bbe60fb2e015663f6b56145c`

---

## 2. 本次提交包含的全部改动（7 个文件，+4,206 / -22）

1. **新增 `client-patch/runtime/WemobaOfflineCustomRoom.cs`**（`1,572` 行）
   - 离线自定义人机房间（方案 B 精做版）与 `WemobaOfflineCustomDriver : LocalBattleDriver`；
   - 三态严格隔离（联机房 / 离线自定义房 / 原生单机），大厅 7 张卡片对称入口重排，10 槽位自由增删人机 + 蓝红换边（含红方视角驱动/商店/`GodxBotRoster` 映射/动态三路分路表/`PVCLoadingCtrl` 防 1v1 误切）+ 右侧原生控制台（预设/3 档难度/换边/清空己方/补满敌方/房内切 6 图）。
2. **新增 `client-patch/runtime/WemobaSmartAiV2.cs`**（`1,603` 行）
   - 人机 AI 深度智能化 v2（严格英雄 `ActorType == 0` 专属，防御塔/水晶/小兵/野怪 0 侵入）；
   - 4 档分级 + `1v5/2v5` 非对称限流器 + 效用评分防抽搐索敌 + 塔仇恨/尾兵预撤退/安全回城 + 护甲折算尾刀控刀/赢团抱团推塔/顺路收野控龙/技能加点修复 + 解锁 `1000.xml` 70% 蓝量锁/Gank 修复/友军护盾治疗/连招预判/受控清线/远程走 A；
   - 已通过 CIL 审计：`5,646` 行 CIL，**`0` 条 `float32/float64` 指令**，**`0` `MethodSpec`**。
3. **更新 `client-patch/runtime/WemobaHeroFixes.cs`**（`+391` 行）
   - **`Batch H2`**：`SNAttack::LogicEnterDamage` 8 个一次性强化普攻变体白名单脱手核销（不碰普通走 A）、`#90` 1 技能 `SetDirTransform` 动态 `iDist` 与 `HeroTimeMove` 起飞即挂隐身、`GetPositionRoleToward` + `TeleportNode` `rotToHit=true` 纯定点朝向、`Transparent::OnStart` 防 `timeLen<=0` 除零及 `#33/#90` 防闪现；
   - **`Batch H3`**：`DoHurtEffect::CalcHitValue` 纯 `Int64` 定点护甲/魔抗/穿透/魔免/打龙封顶修复（`#33/#35/#37/#44`）；
   - **`Batch H4` 尾项**：补齐剩余全部 10 位 Batch 1/3/4 英雄（`#30/#33/#34/#35/#38/#71/#75/#80/#91/#95/#97`）死亡回放表头伤害类型对齐。
4. **更新 `client-patch/runtime/WemobaLanNativeRoomUI.cs`**（`+41` 行）：联机建房/加房入口加 `WemobaOfflineCustomRoom.ResetAllState(true)` 互斥守卫，并暴露 8 个既有底层方法为 `internal` 供复用。
5. **更新 `client-patch/runtime/WemobaLanRoomOverlay.cs`**（`+1` 行）：`Update()` 中追加 `WemobaOfflineCustomRoom.Tick()`。
6. **更新 `client-patch/runtime/LanHooks.cs`**（`+274 / -11` 行）：接入离线自定义房、Batch H2/H3 与 Smart AI v2 全部薄转发入口（复用 `ShouldSkipOnlineHeroAIFoundation` 与 `ShouldSkipOfflineBotRosterResult(PvpBattleStatistic)`）。
7. **更新 `client-patch/patcher/WemobaPatcher.cs`**（`+346 / -10` 行）：追加 `PromoteVisibility` 所需类型（1,569 字段 `IsNotSerialized` 全绿）、`ApplyFeatureAHooks` 离线自定义入口与 `ApplyStageBPackage2Hooks`。

---

## 3. 包 1 会话合入步骤与注意事项

```bash
cd /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan
git merge feat/pkg2-stage-b-full
```

- **预计仅可能出现少量局部合并冲突的位置**（保留双方改动即可）：
  1. `client-patch/patcher/WemobaPatcher.cs`：`PromoteVisibility` 列表末尾、主流程 `ApplyFeatureV8...` 之后的调用处；
  2. `client-patch/runtime/LanHooks.cs`：文件末尾新增方法区、`EnsureOfflineModeClean()`、`CreateBattleDriver()`。
- **合并后发 `v10` 底包必查项**：
  1. **提升 `clientBuild` / 服务端 `minClientBuild`**（因为 Batch H2/H3 英雄数值修复与 Smart AI v2 影响联机逻辑帧，需防止老客户端与 `v10` 混排触发 Desync）；
  2. 跑完整 `HD_MAP_MODE=orig bash client-patch/build.sh`（及 `DEV_HOTFIX=1` 如需热更底包），确认 5 道静态门禁 0 错 0 警；
  3. 合并验证完毕后，可删除本备忘文件与临时 worktree：
     ```bash
     git -C /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan worktree remove /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan-pkg2
     git -C /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan branch -d feat/pkg2-stage-b-full
     ```
