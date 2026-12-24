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

## 4. 下一版底包（`v10`）待办备忘（2026-12-24 记录）
- **大厅设置放开 4 档画质切换 + 独立 30/60 帧切换（零串联方案）**（调研详档：`.gemini-task/20261224-214041/result.md`）：
  - **为何需进底包**：当前 `WemobaPatcher.cs:2242-2251` 将 `SystemSetingsData::get_PictureToggle()` 硬锁为 `3`、`LODManager` 锁死高配、`get_FrameRate()` 锁死 `5`，需重编底包解除并全部转发至 `LanHooks`（之后可 100% 热更调参）。仅大厅设置切换、下一局生效（原版局内 `PVPSetingsCtrl` 无画质选项）。
  - **严禁直接切换场景文件（二进制已实锤 2 个混排串联雷）**：
    1. 烘焙 `NavMesh` 不一致：3v3 `moba2`/`moba2_s`（127,792 B）与 `moba_HD`（67,624 B）完全不同；5v5 `moba3_new_s`（180,800 B）与 `moba3_HD`（181,104 B）差 304 字节；
    2. 5v5 草丛触发盒坐标漂移：`moba3_new`/`moba5` 与 `moba3_HD`/`moba5_HD` 多处 `GrassTriggerObj` Z 轴差 `0.001f`（10 D4 单位）。
  - **必须修掉的原版隐藏 Bug**：拦截/NOP `HDSceneController::DeleteHDPackage()`，防止切低画质（`PictureToggle == 2`）时物理删除本地 54MB `HDScenes` 包导致切回高清时触发停服 CDN 失败。
  - **推荐实现（同图底 + 4 档纯渲染降级）**：
    - 联机 10 台手机强制加载同一份高清场景底座（确保 `NavMesh` / `MapBaseY` / 草丛触发盒 / 泉水门 100% 一致）；
    - 低（`2`）/ 中（`0`）/ 高（`1`）/ 高清（`3`，新 key `Wemoba_PictureToggle_v1` 默认 `3`）按档位动态切换 `QualitySettings`、`Shader.globalMaximumLOD`、`effect_low.bytes`、`*_pre_low` 低模、`POSTEFFECT`/`DISTORT`、隐藏 `scene/scene_lod0`、关闭地图 `3,454` 个 `TouchBlend`/`T4MPlantObjSC` 动态草脚本；特效池维持安全下限（如 `64/96/16/24`）避免吃掉弹道；
    - 30/60 帧可独立切换，但必须永久锁死 `HalveFram = false`，不影响 15Hz 逻辑帧同步。
