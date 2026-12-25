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

## 5. 底包 `v10`（包 1）：iOS `1.21.1` 无损高保真贴图全量回移植（2026-12-25 已实现并过 5 道静态门禁，待包 1 其余改动完成后一起提交推送）
- **已完成落地**（只读数据源：`/Users/xianjuchuxiawushuiqi/Downloads/全民超神_1.21.1.ipa` Build `134650`，已核实不含 `HDScenes.unity3d`、无新英雄/配置，仅移植经客观指标验证净胜安卓原版的高保真贴图）：
  - **回移植与重封流水线**（`client-patch/patcher/patch_ios_lossless_assets.py` + `patch_ios_bindata_assets.py` + `repack_apk.py` + `build.sh`）：
    - 纯标准库 `UnityWeb v3` + `SerializedFile v9` 原位重封，强制写入显式 8 字节 LZMA 解压长度（根治旧 `UnityPy` `size=-1` 导致的 Unity 4.6/4.7 加载失败），支持 `IOS_LOSSLESS_ASSETS=1` 默认开关与 `.ios-lossless-cache` 缓存复用；
    - 共回移植 **`151` 个文件、`228` 张贴图**（包 1 最终 APK 净增约 `+4.85 MB`，`653 MB`，SHA-256 `d62bf1a968232147d83aaae528fde7868b05fcb0a5eaf427689a72513addc14f`）：
      1. **`105` 个 `assets/Res/*.bytes`（`182` 张贴图）**：6 套大厅动态背景无损层（16 张，消除 `RGBA4444` 16 阶色带）、`effect_high/low` 技能指示器与无损特效（含按 Material `_AlphaTex` 指针精准配对的 `512×512 circle` 与 S2 零改 Shader 方案）、119 处英雄 `_DiffuseWarpTex` Lightwarp LUT（`256×32 RGB24`），以及经 EdgeEnergy + 视觉筛选净胜的 5 张高分特效（`ice_021`/`dazhaobing`/`trail_021`/`CFX_T_Anim7_Electricity`/`electric_075`，剔除 3 张 PVRTC 振铃退化项）；
      2. **`46` 个 `assets/bin/Data/<32-hex>`（`46` 张内置贴图）**：23 张局内血条/蓝条/小兵血条/进度条、11 张高频常驻 UI 与快捷轮盘（`FastCall`+`_alpha`、`xiabianlan`、`dingbulan-`、`PVP_5v5_line` 等）、2 张内置英雄 Lightwarp、10 张内置熊猫背景副本与 `MapScenePic 2` 预览图（3 张同尺寸 `360×403` 由 38–39.5 dB PSNR 唯一配对）。
  - **覆盖安装清缓存守卫**（`client-patch/runtime/LanHooks.cs`：`EnsureIosLosslessAssetCacheClearedOnce`）：以 `Caching.ready` + `PlayerPrefs` 键 `Wemoba_IosLosslessAssets_v1` 守卫，首次启动触发一次 `Caching.CleanCache()`，防止老包覆盖安装继续命中旧 `WWW.LoadFromCacheOrDownload` 磁盘缓存。
  - **Gate 3 自动验真**：`build.sh` 已对签后 APK 内全部 151 项校验 SHA-256、显式 LZMA 头与 `SerializedFile v9` 头。
- **待办（随包 1 统一提交与推送）**：
  - 未 `git commit` 文件：`client-patch/build.sh`、`client-patch/patcher/repack_apk.py`、`client-patch/runtime/LanHooks.cs`、`client-patch/patcher/patch_ios_lossless_assets.py`、`client-patch/patcher/patch_ios_bindata_assets.py`、`docs/TODO-ROADMAP.md`；
  - 待包 1 其余 Bug 修复（见 `docs/MEMO-20261225-BUGFIX-BATCH.md`）合入完毕后统一重编、真机验收并一起提交推送。
