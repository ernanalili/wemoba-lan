# 《全民超神》苹果 iOS HD 高清画质深度调研报告

## 核心结论（置顶）

1. **全网公开渠道结论**：经多维度交叉检索，**未找到任何可验证、可公开下载的《全民超神》iOS `.ipa` 砸壳包或 iOS 版 `HDScenes.unity3d`**（游戏已于停服后从 App Store 下架，最后正式版本为 `1.21.1 (134666)`）。
2. **本地 APK 底层实证结论**：对纯净 V54 `Assembly-CSharp.dll` 的全量 IL 审计证实，**游戏代码中不存在任何 iOS 独享的高级渲染特效分支**（无 iOS 专属水面反射、无 iOS 专属 Bloom/后处理、无 iOS 专属 Shader LOD）。当年「苹果 HD 画质吊打安卓」的根因只有 3 条平台判断差异（安卓低分降级陷阱、`1280px` 锁宽、初始帧率档位），再加上安卓官方包当年使用初代 `ETC1` / `RGBA4444` 而非现代 `ETC2`。
3. **最务实路线**：**不需要继续死磕寻找绝版 `.ipa`**。现有纯净 V54 补丁已开启全部隐藏高画质开关并超越原版 iOS 的渲染管线参数（原生全分辨率 + `60fps` + `2x MSAA` + `16x AF` + `High` 阴影 `35m` + `Shader.globalMaximumLOD=310`）。若希望纹理颗粒度进一步超越当年 iOS HD，直接在 V54 官方 `HDScenes.unity3d`（`54.15 MB`，`193` 张贴图）上执行**离线 2× 超分并重编码为安卓原生 `ETC2_RGB4` / `ETC2_RGBA8`（封顶 `2048×2048`）**即可——方案 B/C 的 `.unity3d` 包体约 `102–128 MiB`，显存约 `172–195 MiB`，在现代安卓设备上安全流畅，且**严禁**使用未压缩 `RGBA32`（`1.53–2.35 GiB` 会导致 Unity 4.7 32 位进程 OOM）。

## 一、全网 iOS `.ipa` 与 `HDScenes.unity3d` 线索核查

### 1.1 版本与包名核验
- **最后公开版本**：`1.21.1 (134666)`（2018-12-20 更新记录见 TapTap 历史条目；目前已终止运营）。
- **已验证安卓包名**：公开资料中可见 `com.tencent.tmgp.gods`（官方应用商店分发信息）及社区文章提及的 `com.tencent.tmgp.qmcs`。
- **App Store 状态**：检索 `apps.apple.com` 仅返回无关同名益智应用《全民超神:大脑记忆》（`id1183395465`），腾讯原版《全民超神》iOS 页面已下架不可见。

### 1.2 公开归档与社区渠道逐项核查结果

| 检索渠道 / 关键词 | 核查结果 | 说明 |
| :--- | :--- | :--- |
| Archive.org / `decrypt.day` / `iOSGods` | **无有效公开包** | 搜索 `WeMOBA`、`全民超神` 未命中任何可下载 `.ipa` 归档 |
| GitHub / Gitee | **无有效公开包** | 命中内容仅为无关 SEO/防外挂科普文本提及游戏名，无源码或资源包 |
| `"HDScenes.unity3d"` / `"com.tencent.qmcs"` / `"com.tencent.gods"` / `"com.tencent.wemoba"` | **无有效公开包** | 全网公开索引中无单独提取的 iOS 版 `HDScenes.unity3d` 或对应 `.ipa` |
| 威锋网 / `iphonecake` / `iOS Obscura` / `Momentum Store` / `MTmdev` | **无有效公开包** | 仅见早期新闻/攻略文字提及，未见有效安装包归档 |
| 贴吧 / B站 / 下载站聚合页 | **无有效公开 `.ipa`** | 所谓「iOS 下载」结果均为早期停效链接、安卓 APK 聚合页或垃圾 SEO 站，未发现真实可用的 `.ipa` 校验资源 |

### 1.3 若用户手头有旧苹果设备/备份，如何自行本地提取
1. **旧电脑 iTunes 备份 / 安装包库**：检查旧 Mac 或 Windows 电脑的 `iTunes/iTunes Media/Mobile Applications/` 目录是否残留当年下载的 `*.ipa`（注意未越狱导出的 `.ipa` 仍带 FairPlay DRM，但 **`HDScenes.unity3d` 等 Unity AssetBundle 若在 `Payload/*.app/Data/Raw/` 或沙盒 `Documents/Downloads/Res/ios/` 中，通常本身并非 FairPlay 加密**，可直接解压 `ipa`（本质为 zip）查看是否明文可读）。
2. **旧越狱 iPhone/iPad**：若设备中仍安装有《全民超神》并曾下载过 HD 资源，可直接用 SSH/Filza 从应用沙盒 `Documents/Downloads/Res/ios/` 拷出 `HDScenes.unity3d`，或用 `frida-ios-dump` / `Clutch` 提取脱壳 `.ipa`。
3. **旧 Apple ID 已购记录**：打开旧版 App Store「已购项目」搜「全民超神」；不过腾讯停服下架游戏通常已从服务器端关闭重下载通道，仅当旧机本地仍有缓存数据时可用。

## 二、本地 V54 APK 底层实证：到底存不存在 iOS 独享画质？

已只读解压 `game-adventure-v54-android15.apk` 的 `assets/bin/Data/Managed/Assembly-CSharp.dll`，通过 `monodis` 全量扫描 `Application::get_platform()`、`SystemInfo` 图形能力检测、`Shader::set_globalMaximumLOD`、`HDSceneController`、`QSWater`、`FXBloom`、`WeMobaPostProcessChain`、`PostEffectHelper` 等全部相关类（临时目录已立即清理）。

### 2.1 平台分支全景扫描结果
- 全程序集共检出 **`58` 处 `Application::get_platform()` 调用**，分布在 **`29` 个唯一方法** 中。
- 绝大多数与画质无关（如输入法、文件路径、分享截图、免流量 URL、DPI、登录平台标识、录屏支持检测）。
- 与 **渲染画质 / 分辨率 / 帧率** 有关的平台分支**仅此 3 处**：

| 类与方法 | 平台差异（IL 常量：`8 = IPhonePlayer`, `11 = Android`） | 实际影响与现状 |
| :--- | :--- | :--- |
| `LODManager::GetLodLevel()` | 仅 Android (`0x0b`) 执行 `rank <= 3500` 判低配陷阱，再叠加 `Performance::estimateRank()` 对 Adreno 乘 `0.6`、未知新 GPU 记 `0` 分 | 当年安卓旗舰被误判为 Low 档；**当前 V54 补丁已强锁 `1`（High）并封堵 `UseMiddleEff/UseLowEff/AutoLOD`** |
| `Resolution::ResetScreen()` | iOS (`0x08`) 豁免跳过宽高比 `>1.5` 强锁 `1280px` 宽度的降采样 | 当年安卓被压到 720p；**当前 V54/V55 已改为原生物理分辨率** |
| `SystemSetingsDataCache::InitSettings()` | 初始化 `FrameRate` 默认档位时区分 iOS (`0x08`) 与 Android (`0x0b`) | 安卓默认易落入 30fps；**当前 V54 补丁已强锁 `eFrame60 (5)` 与 `targetFrameRate = 60` + `vSyncCount = 0`** |

### 2.2 高级特效类核验（**零 iOS 专属分支**）
- **`HDSceneController`**：含平台关键字（`ios` / `iphone` / `android` / `platform` / `pvr` / `etc`）的指令数为 **`0`**。
- **`QSWater`（水面）**：仅在 `Start()` 收集子网格材质、`Update()` 写入 `WavePara`（`waveDir`, `specularExp`, `waveSpeed`, `waveSize`）向量；**零反射 RenderTexture、零平台判断**。
- **`FXBloom` / `PostEffectHelper` / `WeMobaPostProcessChain`（泛光与后处理）**：`FXBloom::CheckSupport()` 仅检测 `SystemInfo.supportsImageEffects && SystemInfo.graphicsShaderLevel >= 20`；`PostEffectHelper` 与 `WeMobaPostProcessChain` 仅受 `LOD_TYPE.POSTEFFECT` 与 `LODManager.GetDistortTexSize()` 控制；**零 iOS 专属分支**。
- **`Shader.globalMaximumLOD`**：共 9 处调用，全部由 `LODManager::NotifyShaderLod()`（`310` vs `210`）、`ConfigMgr`/`MemorySeverMgr` 配置及测试场景 `CharaTest` 控制；**只要处于 `UseHighEff()`，安卓与 iOS 运行的是同一套最高 Shader LOD（`310`）**。

### 2.3 安卓官方 `HDScenes.unity3d` vs 当年 iOS 版的真实贴图差异
依据 `wemoba-lan/hd-map/hdscenes-report.md` 字节级盘点，V54 安卓官方 `HDScenes.unity3d`（`54,153,897` B，SHA-256 `afc8dab5...`）包含 `3` 张 HD 场景（`moba_HD` / `moba3_HD` / `moba5_HD`）和 **`193` 张 `Texture2D`**（原始纹素 `66.77 MiB`）：
- **`184` 张 `ETC_RGB4`（初代 ETC1，4bpp）**：覆盖所有地表拼块、建筑漫反射、法线贴图与 `12` 张烘焙光照图。ETC1 缺乏 Planar / T / H 编码模式，在石砖渐变与法线贴图上比 iOS 同码率 `PVRTC4` 或现代 `ETC2` 更容易出现 `4×4` 块伪影。
- **`5` 张 `RGBA4444`（16bpp）**：用于半透明树冠/植物与法线，当年因 OpenGL ES 2.0 缺少 `ETC2_RGBA8` 被迫降为每通道仅 16 阶色深，边缘渐变断层明显。
- **`4` 张 `ARGB32`（32bpp）**：3 张 `128×128` 河道水波贴图与 1 张 `64×64` 默认粒子。
- **分辨率层级**：`6` 张 `2048×2048`、`88` 张 `1024×1024`（主力层，占贴图总体积 `72.1%`）、其余为 `512×1024` 及以下小尺寸贴图。

> **对比结论**：当年苹果版 HD 与安卓官方 HD 的底层场景模型、节点（`scene/scene_lod0`）与 Shader 特效管线是同一套代码资产；差异主要来自（1）安卓当年的硬件评分降级与 720p/30fps 默认锁；（2）安卓 `ETC1`/`RGBA4444` 与苹果 `PVRTC4` 的压缩格式差异。

## 三、在安卓上直接还原并超越当年苹果 HD 画质的方案与代价

在当前纯净 V54 补丁已经锁定 **`Fantastic`（`masterTextureLimit=0`）+ 原生分辨率 + `60fps` + `2x MSAA` + `16x AF` + `High` 阴影（`35m`）+ `Shader LOD 310`** 的基础上，若想进一步提升地图贴图清晰度，可在现有 `HDScenes.unity3d`（官方原版画风母本）上执行离线 2× 超分并重编码为安卓 OpenGL ES 3.0+ 原生 **`ETC2`**：

| 方案 | 目标格式策略 | 全包贴图总显存 (VRAM) | 预估 `.unity3d` 体积（相对 V54 `51.65 MiB`） | 画质与稳定性评价 |
| :--- | :--- | ---: | ---: | :--- |
| **当前基线（纯净 V54）** | 原生 `ETC_RGB4` + 5 张 `RGBA4444` | `66.77 MiB` | `51.65 MiB`（`+0`） | 已达官方原版 HD 满血渲染，AF/MSAA/阴影已超越当年 iOS |
| **方案 B（主力推荐）**：核心地表 + 建筑/龙殿/构件（88 张）2× | `ETC2_RGB4`（4bpp），封顶 `2048²` | `172.52 MiB` | `~102–115 MiB`（`+50~63 MiB`） | 显著超越当年 iOS 锐度与色块控制，现代安卓安全流畅 |
| **方案 C（画质天花板）**：地表 + 建筑 + `≥512px` 植被岩石（122 张）2× | 不透明 `ETC2_RGB4` + 5 张镂空植被改 **`ETC2_RGBA8`（8bpp）**，封顶 `2048²` | `~195 MiB` | `~112–128 MiB`（`+60~76 MiB`） | 树叶显存反降一半且告别 `RGBA4444` 断层，推荐配合 `hdscenes_textures.py` 流水线落地 |
| **禁止方案**：核心 88 张 / 全量 181 张 `RGBA32` | 未压缩 32bpp | `1.53–2.35 GiB` | `450–750+ MiB` | Unity 4.7 为 32 位 `armeabi-v7a`，解压反序列化必触发 OOM 闪退 |

> 注：本报告为纯只读调研，未改动 `wemoba-lan/client-patch/` 或任何 APK 文件；临时反编译目录均已删除。

DONE
