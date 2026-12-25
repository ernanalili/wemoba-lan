# 包 1（`v10` 画质/帧率零串联切换）待合并交接备忘

> 记录时间：2026-12-25 10:05  
> 状态：**已全部实现、通过全部 5 道静态门禁 + 16 处 `monodis` IL 逐条核验并已提交至 `feat/stage-b-unified`**，等待与包 2（`feat/pkg2-stage-b-full`）、iOS 无损贴图回移植及当日 Bugfix 批次一起统一合并打包发 `v10`。

---

## 1. Git 分支、提交与已验证产物位置

- **所在分支**：`feat/stage-b-unified`
- **提交哈希**：`d2338ef`（`feat(v10): unlock 4-tier zero-desync graphics quality & independent 30/60fps toggle`，基于 `1a574b7`）
- **已验证签名 APK（独立快照，`HD_MAP_MODE=orig`, `DEV_HOTFIX=0`）**：
  - `/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/client-patch/out/wemoba-lan-unified-a17-stageA-v10-signed.apk`（`648 MB`）
  - SHA-256：`9528b6b22bec6cd94d0916301091b104a2bd1e5d8971dd22047a79da7b92c7c8`
- **热更 ABI 保护状态**：未覆盖 `client-patch/out/hotfix-abi.txt` 与 `hotfix-abi-symbols.txt`，不影响现网 `v9` + `v9.6` 随时发热更。

---

## 2. 本次提交包含的全部改动（4 个文件，+653 / -46）

1. **新增 `client-patch/runtime/WemobaGraphicsQuality.cs`**
   - **零串联统一高清图底**：无论大厅设置选低/中/高/超清哪一档，统一路由至同一份权威高清场景底座（`moba_HD` / `moba3_HD` / `moba5_HD`），并阻止回落至 `*_s` 低模场景，确保 10 台手机 `NavMesh`、`MapBaseY`、`GrassTriggerObj` 与泉水门 100% 逐字节一致。
   - **4 档纯渲染降级**（独立 `PlayerPrefs` 键 `Wemoba_PictureToggle_v1`，新老安装均默认 `3` 超清）：
     - 低（`2`）：`Fastest`、`ShaderLOD 210`、`effect_low (LOD 2)`、低模角色、隐藏 `scene/scene_lod0`、禁用 `TouchBlend`/`T4MPlantObjSC` 与纯装饰性 `scene` 环境粒子（`ParticleSystem.Pause()` + `Renderer.enabled=false`），特效池下限 `64/96/16/24`；
     - 中（`0`）：`Fastest`、`ShaderLOD 210`、`effect_low (LOD 1)`、低模角色、隐藏 `scene/scene_lod0`、禁用 `TouchBlend`/`T4MPlantObjSC`，特效池 `80/120/20/32`；
     - 高（`1`）：高模 + 高配特效 + `Fantastic` + `ShaderLOD 310` + 保留 `scene/scene_lod0` 与扭曲，关全屏后处理 `POSTEFFECT` 与 `TouchBlend`，特效池 `128/192/32/48`；
     - 超清（`3`）：满血全开，与 `v9` 基线 100% 一致。
   - **独立 30/60 帧控制**（独立键 `Wemoba_FrameRate_v1`，默认 `60fps`，录像回放优先走 `ActiveReplayCtrl.TargetFps`）：与画质档位正交解耦，低画质不再被原版 `RefreshRateCtrl(LowBattary)` 偷锁 30fps，永久维持 `HalveFram = false`。
2. **更新 `client-patch/runtime/LanHooks.cs`**（`+50 / -12`）
   - 新增 8 个静态薄转发入口：`GetPictureToggle`、`SetPictureToggle`、`GetDefaultLodLevel`、`ApplyGraphicsQuality`、`GetFrameRateSetting`、`SetFrameRateSetting`、`ResolveBattleSceneName`、`OnDeleteHDPackageBlocked`；
   - `ApplyFrameRateAndVSync()` 改用 `WemobaGraphicsQuality.ResolveTargetFps()`；`EnsureBootstrap()` 冷启动应用一次画质；`EnsureBattleEffectPoolCaps()` 走静态缓存分档；`OnBattleInit()` 进图后调用 `WemobaGraphicsQuality.ApplyGraphicsQuality(true)` 执行场景级纯表现裁剪。
3. **更新 `client-patch/patcher/WemobaPatcher.cs`**（`+119 / -33`）
   - 改造 `ApplyFeatureBGraphicsAnd60Fps()`：解除 `SystemSetingsData::get/set_PictureToggle`、`ApplyPictureToggle`、`get/set_FrameRate`、`LODManager::GetLodLevel/UseHighEff/UseMiddleEff/UseLowEff/AutoLOD` 的 IL 硬锁并全转发至 `LanHooks`（之后可 100% 热更调参）；
   - 封死原版切低画质删 54MB 本地包的陷阱（`HDSceneController::DeleteHDPackage()` -> `OnDeleteHDPackageBlocked()`）；
   - 将 `GodxVisuals::HighScene`、`LevelDataBase::GetMapFileName` 全部经 `ResolveBattleSceneName` 归口，并中和 `MAMI.TransAction::ChangeScene` 中 3 处 `moba2_s`/`moba3_s`/`moba3_new_s` 字面量；
   - 永久保持 `MAMI.GameContext::get_HalveFram()` 为 `ldc.i4.0; ret`，并清理孤立辅助函数 `ForwardInstanceVoidTo`。
4. **更新 `docs/TODO-ROADMAP.md` 第 4 节**：记录 `v10` 画质/帧率模块落地状态。

---

## 3. 统一合并与最终发版必查清单

1. **合并冲突评估**：
   - 本提交仅改动 `WemobaPatcher.cs` 中段 `ApplyFeatureBGraphicsAnd60Fps` 与 `LanHooks.cs` 的 `ApplyFrameRateAndVSync` / `EnsureBootstrap` / `EnsureBattleEffectPoolCaps` / `OnBattleInit`，与包 2（`feat/pkg2-stage-b-full`）及 iOS 无损贴图改动几乎无重叠；若 `LanHooks.cs` `EnsureBootstrap()` 附近出现局部邻近冲突，**保留双方调用即可**（`EnsureIosLosslessAssetCacheClearedOnce` + `WemobaGraphicsQuality.ApplyGraphicsQuality(false)` 互不干扰）。
2. **版本号与联机门禁**：
   - 单看本提交（画质/帧率）本身与现网 `v9`（`CLIENT_BUILD_VERSION = 10`）100% 同帧兼容；
   - **但合并包 2（Batch H2/H3 英雄数值修复 + Smart AI v2）后，必须同步升级 `LanBuildInfo.CLIENT_BUILD_VERSION`（`10 -> 11`）与服务端 `MIN_CLIENT_BUILD`**，避免新旧底包混排串联。
3. **最终发版构建**：
   - 全量合齐后同时跑 `HD_MAP_MODE=orig DEV_HOTFIX=0`（正式包）与 `DEV_HOTFIX=1 HOTFIX_VERSION=v10`（热更底包，生成新版 `hotfix-abi.txt` / `hotfix-abi-symbols.txt`），确认 5 道静态门禁全绿后再推云端分发。
4. **真机验收 4 项**：
   - 大厅设置 4 档画质切换持久化 + 切「低」再切回「超清」不删包不弹 CDN 下载；
   - 低画质 vs 超清画质混排 5v5 / 3v3 全程 0 串联；
   - 确认原版大厅设置面板的帧率按钮是否可见（若需显式按钮，合版后可纯热更补齐）；
   - 顺带复验 `v9.6` 霜狼/吕布造墙 0 串联、5v5 经典超级兵与非无限火力模式塔血量。
