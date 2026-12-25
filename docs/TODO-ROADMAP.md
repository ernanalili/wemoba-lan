# WeMOBA LAN 后续迭代路线图（待办备忘）

## 1. 高版本 Android（16 / 17）、骁龙 8 Gen 3 兼容 & 全品牌强制全面屏/挖孔屏适配（后续安排）
- **背景**：当前基线 `v1.0-lan-stable` 使用 `targetSdkVersion=24`、纯 32 位 `armeabi-v7a`（Unity 4.7.1f1），且 `AndroidManifest.xml` 中完全缺失 `android.max_aspect`、小米 `notch.config`、华为 `android.notch_support` 与 `LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES` 声明。导致在小米/华为/OPPO/vivo/红魔等非魅族机型上被系统层默认套黑边/避开挖孔，Unity 拿不到完整屏幕宽高。
- **规划事项**：
  1. 在 `AndroidManifest.xml` 补齐 `android.max_aspect=2.5`、`android.notch_support=true`、`notch.config=portrait|landscape`，并在主 Activity 启用 `LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES`（Android 9+），让所有品牌全面屏/挖孔屏手机安装即默认全屏；
  2. 排查并升级 `AndroidManifest.xml` 的 `targetSdkVersion`（`24 → 28/30+`），同步修补对应的 Java 层运行时权限、隐式广播接收器与外部存储适配，消除 Android 16/17 低 targetSdk 安装拦截；
  3. 核查并评估剥离或桩掉高版本安卓/Tango 转译器下易引发闪退的老旧 32 位非必需 `.so`（如 `libtersafe.so`、`libBugly.so`、`libxguardian.so` 等）；
  4. 核查 APK 签名方案（v2/v3）与 `zipalign` 4KB/16KB 对齐，确保在新版 HyperOS / RedMagicOS / Android 17 上免 `adb` 直接安装流畅运行。

## 2. 下一版联机体验收口（`Batch S` 优先合入）
- **同队禁重复英雄（防撞英雄）**：非克隆模式（5v5/3v3/1913 无限火力等）下，同队已有玩家选中/锁定的英雄，本队其他人不可重复选择/锁定（客户端 3D 选人置灰拦截提示 + 服务端 `SELECT_HERO_REQ` 权威防重校验，克隆模式 `1914` 保持允许同队重复，并评估是否加房主开关）。
- **9 真人局「双方像打人机」根因修复** + **空白结算页（`ResultData.GetWinLoseResult` 空指针）修复**：待 `audit-p0-multiplayer-feels-like-bots.md` 出炉后一并根治。
- **局内切敌 / 切防御塔筛选修复**（不再切到自家队友、小兵、已死亡敌方英雄）：待 `audit-target-switch-bug.md` 出炉后一并修复。
- **体检 1 & 体检 3 揪出的 7 项联机 P1 隐患**：7.5s 看门狗时机、断线瞬间投降丢包、超长断线 `REPLAY_RESP` 滑窗与历史裁剪退出、商店连点防抖、多真机同帧结算 `ERROR` Toast 过滤、服务端 `frameHistory` 帧数上限。

## 3. 已完成蓝图与隔离验证、待排期合入的新特性
- **离线自定义人机房间（方案 B 精做版）**：`wemoba-lan/audits/audit-offline-custom-room-b.md`
- **敌方人机 AI 深度智能化 v2**：`wemoba-lan/audits/audit-smart-ai-v2.md`
- **全英雄技能修复**：见 `wemoba-lan/audits/review-v1-server-and-heroes-plan.md` 与 `audit-all-heroes-batch-1..4.md`、`audit-tunshen-skills.md`

## 4. 底包 `v10`：大厅 4 档画质 + 独立 30/60 帧零串联切换（2026-12-25 已实现并过 5 道静态门禁）
- **已完成落地**（调研详档：`.gemini-task/20261224-214041/result.md`）：
  - **底包 IL 全面解锁与热更转发**（`WemobaPatcher.cs`）：将 `SystemSetingsData::get/set_PictureToggle`、`ApplyPictureToggle`、`get/set_FrameRate`、`LODManager::GetLodLevel/UseHighEff/UseMiddleEff/UseLowEff/AutoLOD`、`GodxVisuals::HighScene`、`LevelDataBase::GetMapFileName`、`HDSceneController::DeleteHDPackage` 全部转接至 `LanHooks`（之后可 100% 热更调参），永久维持 `GameContext::get_HalveFram = false`，并中和 `TransAction::ChangeScene` 的 `*_s` 低模场景分流；
  - **零串联场景底座 + 4 档纯渲染降级**（`WemobaGraphicsQuality.cs`）：
    - 联机与全模式统一加载同一份高清场景底座（`moba_HD` / `moba3_HD` / `moba5_HD`），确保 `NavMesh`、`MapBaseY`、`GrassTriggerObj` 与泉水门 100% 逐字节一致；
    - 新独立键 `Wemoba_PictureToggle_v1` 默认 `3`（超清），低（`2`）/ 中（`0`）/ 高（`1`）/ 超清（`3`）分档控制 `QualitySettings`、`Shader.globalMaximumLOD`、`effect_low.bytes`、`*_pre_low` 低模、`POSTEFFECT`/`DISTORT`、`scene/scene_lod0`、`TouchBlend`/`T4MPlantObjSC` 动态草木与低档纯装饰环境粒子，特效池维持安全下限（`64/96/16/24`、`80/120/20/32`、`128/192/32/48`）；
    - 新独立键 `Wemoba_FrameRate_v1` 默认 `60fps`，30/60 帧与画质正交解耦且不触碰 15Hz 逻辑帧。
  - **待真机验证与发布**：待推装实测 4 档切换 + 混排联机验证，以及确认是否同步打 `DEV_HOTFIX=1` 热更底包并推送云端分发。
