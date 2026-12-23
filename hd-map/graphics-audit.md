# 《全民超神》画质管线、HD 地图开关与满血渲染代码审计报告

## 1. 审计范围与反编译基线

- **目标样本（只读）**：
  - `game-adventure-v55-merged-a16.apk`（`762,143,933` 字节）：提取 `assets/bin/Data/Managed/Assembly-CSharp.dll`（`140,853,760` 字节）、`Assembly-CSharp-firstpass.dll`、`UnityEngine.dll` 及 `assets/bin/Data/mainData`（`7,458,780` 字节）。
  - `game-adventure-v54.apk`（`581,957,625` 字节）：提取原版参考 `Assembly-CSharp.dll`（`61,850,624` 字节）与原版 `assets/Res/HDScenes.unity3d`（`54,153,897` 字节）做交叉比对。
- **反编译环境与防崩溃要点**：
  - 工具：`/opt/homebrew/bin/monodis`（Mono CIL Disassembler）。
  - `MONO_PATH` 隔离策略：将 APK `Managed/` 目录下除 `mscorlib.dll` 以外的全部依赖程序集（含 `UnityEngine.dll`、`System.Core.dll`、`System.dll`、`System.Xml.dll`、`Mono.Security.dll`、`Assembly-CSharp-firstpass.dll` 等）放入独立目录作为 `MONO_PATH`，剔除 Unity 2.0 `mscorlib.dll` 以避免与宿主机 Mono 运行时冲突，同时保留 `System.Core` 等程序集避免类型解析段错误。
  - 产出校验：V55 `Assembly-CSharp.dll` 完整反编译为 `1,773,911` 行 IL（`73,034,230` 字节，退出码 `0`，`stderr` 零报错）。

## 2. 核心渲染与画质控制类/方法全景表

| 功能域 | 类名（命名空间） | 关键方法签名 | V55 RVA | 功能与审计结论 |
| :--- | :--- | :--- | :--- | :--- |
| HD 资源自释放 | `IIPSVersionUpdate` | `private static void EnsureEmbeddedHdResources()` | `0x24bf54` | 启动时将 `Assembly-CSharp.dll` 内嵌 `.mresource`（`qmcs.hd.HDScenes.unity3d`）释放到 `persistentDataPath/Downloads/Res/android/HDScenes_92f25a2d.unity3d`，并将 `PlayerPrefs["PictureToggle"]` 设为 `3` |
| 外部资源路径 | `AppMgr` | `public string get_ExtAssetBunldePath()` / `get_ExtAssetBunldePathURL()` | `0x7faa7` / `0x7fabf` | Android 下指向 `Application.persistentDataPath + "/Downloads/Res/android/"`；iOS 下指向 `.../Downloads/Res/ios/` |
| HD 场景路由 | `LevelDataBase` | `public static string GetMapFileName(int32 mapID)` | `0xab5b0` | 校验 `HDSceneController.IsHDDevice() && PictureToggle == 3`；满足时把普通地图名转换为 `*_HD`，否则回退到内置普清/低清地图（追加 `"_y"`） |
| HD 包映射与加载 | `HDSceneController` | `GetHDSceneName(string)` / `GetHDScenePackage(string)` / `LoadHDPackage(string)` / `IsHDDevice()` | `0xe1a78` / `0xe1b30` / `0xe1b84` / `0x6244` | 映射 3 张 HD 场景并调用 `WWW.LoadFromCacheOrDownload(ExtAssetBunldePathURL + "HDScenes_92f25a2d.unity3d", 1)` 加载；`IsHDDevice()` 已补丁为恒返 `true` |
| 硬件评分分级 | `Performance` | `public int32 estimateRank()` / `private int32 rankForAdrenoSeries(string)` | `0x1155c8` / `0x115a4c` | 读取 `DeviceRankList` 或按 2014–2015 年旧 GPU 表 + CPU 主频估算分数；Adreno 分数被乘以 `0.6`，现代未知 GPU 记 `0` 分 |
| 全局画质与 LOD | `MAMI.LODManager` | `GetLodLevel()` / `ReviseLOD()` / `UseHighEff()` / `UseMiddleEff()` / `UseLowEff()` / `SetLod(LOD_TYPE, LOD_STATE)` | `0xc870c` / `0xc8804` / `0xc8e00` / `0xc8d04` / `0xc8d7c` / `0xc8a54` | 控制全部 10 项渲染特性（`scene_lod0` 装饰节点销毁/保留、Unity `QualitySettings` 档位、`Shader.globalMaximumLOD` 310/210、后处理、英雄高低模、贴图缩水池） |
| 画质设置应用 | `SystemSetingsData` | `public void ApplyPictureToggle()` / `public int32 get_PictureToggle()` | `0x1ecb1c` / `0x1ecb9c` | `PictureToggle` 为 `1` 或 `3` 时调 `UseHighEff()`；为 `2` 时调 `UseLowEff()`；为 `0`（未初始化）等其他值时调 `UseMiddleEff()` |
| 屏幕与 RT 分辨率 | `Resolution` | `public static void Init()` / `public static void ResetScreen()` | `0xcc0f0` / `0xcc110` | 原版仅豁免 iOS 保留原生 Retina 分辨率，安卓宽高比 `>1.5` 强锁 `1280` 宽；V55 已将宽度阈值改为 `2147483647` 保留原生分辨率并同步 `LODManager.SetCamRTSize` |
| 帧率与 60fps 开关 | `MAMI.RefreshRateCtrl` | `Awake()` / `SetMode(Mode)` / `ApplySetting()` / `RequestBattleRate()` / `RequestUIRate()` | `0xe11e4` / `0xe11d5` / `0xe1218` / `0xe12de` / `0xe12e7` | UI 态由 `Mode` 决定 `30` 或 `60` fps；局内战斗态由 `SystemSetingsData.FrameRate` 决定，仅 `eFrame60 (5)` 为 `60` fps，其余分支锁 `20`/`30`/`40`/`50` fps |

## 3. `HDScenes.unity3d` 加载链路与双份存储机制（关键发现）

### 3.1 关键发现：APK 内存在「双份等字节 `HDScenes.unity3d`」且运行时优先读取 DLL 内嵌资源

交叉比对 APK 目录与 `Assembly-CSharp.dll` 二进制结构后发现，离线融合包采用了 `.mresource` 内嵌自释放机制，APK 内部实际上存有**两份完全相同的 `HDScenes.unity3d`**：

1. **APK 静态资源目录（`assets/Res/HDScenes.unity3d`）**：
   - V54 原版：`54,153,897` 字节（`51.65 MiB`），SHA-256 为 `afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435`。
   - V55 融合版：`95,958,799` 字节（`91.51 MiB`），SHA-256 为 `92f25a2d0eee98803c3d1957b7a29322fae3eba98dc7395018a2d9b57861ee4b`（与 `base.apk.1` 完全一致）。
2. **`Assembly-CSharp.dll` 托管清单资源（`.mresource private 'qmcs.hd.HDScenes.unity3d'`）**：
   - V54 `Assembly-CSharp.dll`（`61,850,624` 字节）：在文件偏移 `3,598,660` 处（前置 `uint32` 长度头 `54,153,897`）完整内嵌了原版 `HDScenes.unity3d`，字节级 SHA-256 同为 `afc8dab5...`。
   - V55 `Assembly-CSharp.dll`（`140,853,760` 字节）：在文件偏移 `3,629,128` 处（前置 `uint32` 长度头 `95,958,799`）完整内嵌了魔改版 `HDScenes.unity3d`，字节级 SHA-256 同为 `92f25a2d...`（这正是 V55 的 `Assembly-CSharp.dll` 暴涨至 134 MiB 的直接原因），紧随其后的是 `.mresource private 'qmcs.hd.HDEnable.ini'`（`14` 字节：`"1.21.1.134666\n"`）。

### 3.2 完整加载执行链

1. **启动自释放（`IIPSVersionUpdate::Start` -> `EnsureEmbeddedHdResources`，RVA `0x24bf54`）**：
   - 拼接外部目录 `V_0 = Application.persistentDataPath + "/Downloads/Res/android/"` 并创建目录。
   - 检查 `V_1 = V_0 + "HDScenes_92f25a2d.unity3d"`（注意 V55 文件名硬编码了魔改包哈希前缀 `92f25a2d`，而 V54 为 `"HDScenes.unity3d"`）是否存在。
   - 若不存在，调用 `Assembly.GetExecutingAssembly().GetManifestResourceStream("qmcs.hd.HDScenes.unity3d")` 以 `81,920` 字节缓冲区流式写出到 `HDScenes_92f25a2d.unity3d`，随后执行 `PlayerPrefs.SetInt("PictureToggle", 3); PlayerPrefs.Save();`，并释放 `HDEnable.ini`。
2. **进图场景名决策（`LevelDataBase::GetMapFileName(int32 mapID)`，RVA `0xab5b0`）**：
   - 从 `MapDesc.szMaskFileName` 取出基础场景名（如 `"moba2"`、`"moba3_new"`、`"moba5"`）。
   - 同时检查两个条件：
     - `HDSceneController::IsHDDevice()` 返回 `true`（V54/V55 在 RVA `0x6244` 均已是 `ldc.i4.1; ret`）；
     - `SystemSetingsDataCache.GetSystemSetingsData().get_PictureToggle() == 3`（即 `PlayerPrefs.GetInt("PictureToggle") == 3`）。
   - 条件满足时调用 `HDSceneController::GetHDSceneName(string)`（RVA `0xe1a78`）执行映射：
     - `"moba2"` -> `"moba_HD"`
     - `"moba3_new"` -> `"moba3_HD"`
     - `"moba5"` -> `"moba5_HD"`
   - 若 `PictureToggle != 3`（例如玩家在设置界面切过画质开关变为 `1` 或 `2`），则跳过 HD 转换；且当 `GameContext.m_IsUseNewMap == true` 时对 `"map1"` / `"moba"` / `"moba2"` 拼接 `"_y"` 后缀，退回内置普清/低清场景（`Assets/Scene/moba2_y.unity` 等）。
3. **外部 AssetBundle 挂载（`HDSceneController::LoadHDPackage(string)`，RVA `0xe1b84`）**：
   - 调用 `GetHDScenePackage(sceneNameHD)`（RVA `0xe1b30`）：在 V55 中，`"moba_HD"` / `"moba3_HD"` / `"moba5_HD"` 全部返回 `"HDScenes_92f25a2d.unity3d"`。
   - 检查 `File.Exists(AppMgr.Instance.ExtAssetBunldePath + pkg)` 为真后，调用 `WWW.LoadFromCacheOrDownload(AppMgr.Instance.ExtAssetBunldePathURL + pkg, 1)`（固定缓存版本号 `1`）将场景包加载进 Unity `Caching` 缓存并切换场景。

> **关键工程警示**：由于游戏运行时实际加载的是 `Assembly-CSharp.dll` 释放到 `persistentDataPath/Downloads/Res/android/` 下的文件，**单纯替换 APK 压缩包内的 `assets/Res/HDScenes.unity3d` 不会在运行时生效**。在正式打补丁时，必须同步替换（或重定向）`Assembly-CSharp.dll` 中的 `.mresource 'qmcs.hd.HDScenes.unity3d'`，并把包名从 `"HDScenes_92f25a2d.unity3d"` 改为原版哈希名 `"HDScenes_afc8dab5.unity3d"`（既避免覆盖冲突，又能天然击穿手机上已残留的 `HDScenes_92f25a2d.unity3d` 文件与 Unity `Caching` version=1 缓存）。

## 4. 高/中/低画质分级机制与「早年安卓默认低画质 vs iOS 默认高画质」根因

### 4.1 为什么早年安卓（乃至现代新旗舰安卓）默认低画质，而 iOS 默认高画质？

反编译 `MAMI.LODManager`、`Performance` 与 `Resolution` 后，定位到三处硬编码平台差异与时代断层缺陷：

1. **`LODManager::GetLodLevel()`（RVA `0xc870c`）的 Android 专属降级分支**：
   - `IL_0044` 处执行 `if (Application.platform == RuntimePlatform.Android)`（枚举值 `0x0b` = `11`）：
     - `rank <= 3500` -> 返回 `2`（低画质 Low）；
     - `rank <= 4500` -> 返回 `0`（中画质 Middle）；
     - `rank > 4500` -> 返回 `1`（高画质 High）。
   - 非 Android 平台（包括 iOS `RuntimePlatform.IPhonePlayer == 8`）直接跳转 `IL_006c`，完全绕过 `<= 3500` 的低画质判定陷阱。
2. **`Performance::estimateRank()`（RVA `0x1155c8`）对现代 Android 硬件的「反向误判」**：
   - 若 `SystemInfo.deviceModel` 不在 2015 年静态白名单 `Resources/DeviceRankList` 中，则实时打分：
     - **高通 Adreno 专属打折**：`Performance::rankForAdrenoSeries` 在查完 `adrenoInfo` 二维表后对分数乘以 `3/5`（`0.6` 倍折算）；
     - **新型号 GPU 归零**：`adrenoInfo` / `maliInfo` 仅收录至 Adreno 3xx/4xx 与 Mali-T6xx/T7xx，现代骁龙 Adreno 7xx/8xx 或天玑 Immortalis/Mali-G 系列全部落入 `"Unknown GPU:"` 分支得 `0` 分；
     - **SELinux 阻断主频读取**：现代 Android 限制应用读取 `/sys/devices/system/cpu/` 主频节点，`HWInfo.getCpuMaxFre()` 读不到真实高频，仅剩 `Min(500, ROM) + Clamp(VRAM, 0, 500) = 1000` 基础分。
   - 结果导致现代旗舰安卓手机得分仅为 `~1000` 分（`<= 3500`），在自动分级下反而被强制打入最低画质 `Low (2)`！
3. **`Resolution::ResetScreen()`（RVA `0xcc110`）对 iOS Retina 的专属豁免**：
   - `IL_001d` 显式硬编码：`if (Application.platform == RuntimePlatform.IPhonePlayer) goto IL_0055;`（枚举值 `8`），令所有 iPhone / iPad 100% 运行在原生 Retina 物理分辨率。
   - 而原版 Android 只要屏幕宽高比 `width / height > 1.5`（几乎所有 16:9 / 20:9 手机），就会执行 `IL_0046` 将分辨率强行压至 `1280 × (1280 / aspect)`（720p）。（注：V54 与 V55 离线包已在 `IL_0013` 将宽度判断阈值改为 `ldc.i4 2147483647`，从而跳过了 1280p 降采样。）
4. **`LODManager::ReviseLOD()`（RVA `0xc8804`）动态掉帧不可逆破坏**：
   - 当处于 `AutoLOD()`（`mForceLOD == false`）时，每 3~5 秒统计一次帧率；只要加载或团战瞬时帧率 `< 15.0f`，就自动将 `mCurrentLOD + 1` 降级。一旦触发 `LOD_TYPE.SCENE_EFFECT` 禁用，场景高模装饰节点会被直接 `Object.Destroy` 销毁，后续帧率回升也无法复原！

### 4.2 `UseHighEff` vs `UseMiddleEff` / `UseLowEff` 的 10 项渲染开关对比

`SystemSetingsData::ApplyPictureToggle()`（RVA `0x1ecb1c`）中：仅当 `PictureToggle == 1` 或 `3` 时调用 `UseHighEff()`；`PictureToggle == 2` 调用 `UseLowEff()`；**其余所有值（含未初始化 `0`）均调用 `UseMiddleEff()`**。而反编译证实 **`UseMiddleEff()` 与 `UseLowEff()` 实际都会把全部 10 项 `MAMI.LOD_TYPE` 设为 `DISABLE (2)`**：

| `MAMI.LOD_TYPE` 枚举 | `UseHighEff()` (`ENABLE=1`) 行为 | `UseMiddleEff()` / `UseLowEff()` (`DISABLE=2`) 行为 | 对应通知方法与视觉影响 |
| :--- | :--- | :--- | :--- |
| `0: SCENE_EFFECT` | 激活并保留 `"scene/scene_lod0"` | 查找 `"scene/scene_lod0"`，**设 `SetActive(false)` 并直接 `Object.Destroy` 销毁** | `NotifySceneEffect` (`0xc8bfc`)：销毁地图精细植被、蝴蝶、水岸光效与高模装饰物 |
| `1: DISTORT` | 广播 `"LodDistort"` 开启热浪/技能空气扭曲 | 关闭空间扭曲特效 | `NotifyDistort` (`0xc8cd2`) |
| `2: MODEL_LOD` | 广播 `"LodModel"`，且 `ActorDisplayCtrl.IsLowRoleModel = false` | 切换低模，且 `ActorDisplayCtrl.IsLowRoleModel = true` | `NotifyModel` (`0xc8cde`)：英雄与野怪模型面数和材质降级 |
| `3: CAM_R_TEX` | 允许主相机离屏 `RenderTexture` 管线 | 禁用主相机离屏 RT | `NotifyCamRT` (`0xc8cf6`) |
| `4: GLOBAL_QUALITY_HIGH` | 调用 `QualitySettings.SetQualityLevel(index("Fantastic"), true)` | 调用 `QualitySettings.SetQualityLevel(index("Fastest"), true)` | `NotifyGlobalQuality` (`0xc8b90`)：**`Fastest` 会触发 `masterTextureLimit=1` 导致全局贴图分辨率腰斩** |
| `5: SHADER_LOD_HIGH` | `Shader.globalMaximumLOD = 310` | `Shader.globalMaximumLOD = 210` | `NotifyShaderLod` (`0xc8b63`)：低于 300 时高光法线、水面高阶反射 SubShader 全部回退为简陋 Diffuse |
| `6: UIPANEL_INTERVAL` | `UIPanel.lateUpdateForceInterval = 0`（每帧更新 NGUI） | `UIPanel.lateUpdateForceInterval = -1`（降频更新血条/UI） | `NotifyPanelLod` (`0xc8b3e`)：低档位下血条与飘字有明显卡顿感 |
| `7: EFFECT` | `ResProxy.Res.SetLOD(0)`（最高粒子/技能特效） | `ResProxy.Res.SetLOD(1)`（删减技能粒子层级） | `NotifyEffect` (`0xc8c84`) |
| `8: SOUND_FAST_BUFF` | 开启 | 关闭（空方法 `ret`） | `NotifySoundFastBuff` (`0x2570`) |
| `9: POSTEFFECT` | 广播 `"LodPostEffect"` 开启屏幕后处理链 `WeMobaPostProcessChain` | 关闭 Bloom / 色彩校正后处理 | `NotifyPostEffect` (`0xc8cea`) |

此外，`ApplyPictureToggle()` 在 `PictureToggle == 2` 时还会置 `ResPoolForNc.useShrink = true` 开启资源池缩水，而 `UseMiddleEff()` / `UseLowEff()` 会调用 `RefreshRateCtrl.inst.SetMode(Mode.LowBattary (0))` 将 UI 帧率锁死在 30fps。

## 5. `QualitySettings`、分辨率与 60fps 帧率底层审计

### 5.1 `QualitySettings` 二进制真相（`UnityEngine.dll` 裁剪限制与 `mainData` 实测数据）

审计 `UnityEngine.il`（L51805..L51847）发现，本游戏搭载的定制裁剪版 Unity 4.7 `UnityEngine.QualitySettings` 类**仅保留了 3 个托管内部调用**：
- `string[] QualitySettings::get_names()`
- `void QualitySettings::SetQualityLevel(int32 index, bool applyExpensiveChanges)`
- `ColorSpace QualitySettings::get_activeColorSpace()`

诸如 `QualitySettings.masterTextureLimit`、`antiAliasing`、`anisotropicFiltering`、`shadows`、`shadowCascades`、`lodBias` **均未在 `UnityEngine.dll` 中暴露 C# Setter 方法**（尝试在 IL 中直接调用这些属性会导致 `MissingMethodException`；唯一暴露在 `UnityEngine.dll` 的贴图采样增强接口是实例方法 `UnityEngine.Texture::set_anisoLevel(int32)` 与 `Texture::set_filterMode(FilterMode)`）。

所有 `QualitySettings` 参数均固化在 `assets/bin/Data/mainData`（Unity `4.6.7p3` 序列化格式 v9，`ClassID = 47`，`PathID = 12`，文件绝对偏移 `609,728`，总长 `160` 字节，初始 `m_CurrentQuality = 0`）的两个档位中：

| 参数字段（Unity 4.7 `QualitySetting` 结构） | `[0] Fastest`（默认启动档 / 中低画质档） | `[1] Fantastic`（`UseHighEff` 高画质档） | 画质影响与「超越原版 iOS」优化空间 |
| :--- | :--- | :--- | :--- |
| `pixelLightCount`（逐像素光源数） | `0` | `1` | `Fantastic` 开启 1 盏逐像素主光源 |
| `shadows`（实时阴影） | `0`（Disable 关闭阴影） | `1`（HardOnly 硬阴影） | `Fantastic` 开启角色/建筑实时阴影 |
| `shadowResolution`（阴影贴图精度） | `0`（Low） | `0`（Low） | 可在 `mainData` 原地提升为 `2`（High）或 `3`（VeryHigh）消除锯齿阴影 |
| `shadowCascades`（阴影级联） | `1` | `1` | 俯视角固定相机单级联最佳 |
| `shadowDistance`（阴影裁剪距离） | `15.0` | `20.0` | 高清大屏边缘阴影易被裁切，可在 `mainData` 提升至 `35.0` |
| `blendWeights`（骨骼蒙皮权重） | `2`（2 Bones） | `4`（4 Bones） | `Fantastic` 英雄动作关节更平滑 |
| **`masterTextureLimit` (`textureQuality`)** | **`1`（Half Res 半分辨率！）** | **`0`（Full Res 完整分辨率）** | **核心杀手：落在 `Fastest` 时哪怕换了 2K 贴图也会被引擎砍回 1K！必须锁死 `Fantastic` (`0`)** |
| **`anisotropicFiltering`（各向异性过滤）** | `0`（Disable） | **`0`（Disable！）** | **超越 iOS 核心项**：MOBA 45° 斜视角下 `0` 导致地面远处极糊；可在 `mainData` 改为 `2`（`ForceEnable` 全局强制 9x/16x AF）或在 C# 遍历 `Texture.set_anisoLevel(9)` |
| **`antiAliasing`（MSAA 多重采样抗锯齿）** | `0`（Off） | **`0`（Off！）** | 可在 `mainData` 改为 `4`（4x MSAA，移动 GPU Tile Memory 硬件级低开销抗锯齿） |
| `softParticles` / `softVegetation` | `0` / `0` | `0` / `1` | `Fantastic` 开启柔和植被混合 |
| `vSyncCount` | `0` | `0` | 关闭垂直同步层限帧，交由 `Application.targetFrameRate` 控制 |
| `lodBias` / `maximumLODLevel` | `0.30` / `0` | `2.00` / `0` | `Fantastic` 下 `lodBias = 2.0` 确保模型保持最高细节层级 |

### 5.2 `Screen.SetResolution` 与相机 RT 分辨率缩放

- `Resolution::Init()`（RVA `0xcc0f0`）在启动时读取物理屏幕 `Screen.width`、`Screen.height` 写入 `MAMI.LODManager.m_camRTSize`，随即调用 `Resolution::ResetScreen()`（RVA `0xcc110`）。
- 在 `game-adventure-v55-merged-a16.apk` 中，`ResetScreen()` 的 `IL_0013` 已被修改为 `ldc.i4 2147483647; ble IL_0055`，因此无论设备宽高比如何，均直接执行 `Screen.SetResolution((int)Screen.width, (int)Screen.height, true)` 与 `LODManager.SetCamRTSize(width, height)`，**原生全分辨率已处于激活状态**。
- 补充加固点：需防止其他模块或后处理链将 `m_camRTSize` 缩小，确保 `ResetScreen()` 保持原生尺寸，且 `LODManager` 始终维持 `UseHighEff()` 状态。

### 5.3 `Application.targetFrameRate` 与全局 60fps 开关

`MAMI.RefreshRateCtrl`（RVA `0xe11bf` 起）是全游戏唯一集中控制帧率的组件（此外个别生命周期初始化处设过默认值，最终每帧均由 `RefreshRateCtrl::LateUpdate` 与 `ApplySetting` 接管）：

- **UI 大厅限帧陷阱**：`ApplySetting()`（RVA `0xe1218`）在 `currSetting == RateType.UIRate (1)` 时检查 `this.mode`；若为 `Mode.LowBattary (0)` 则执行 `Application.set_targetFrameRate(30)`（`0x1e`），仅 `Mode.Smooth (1)` 设 `60`（`0x3c`）。一旦之前落入过 `UseMiddleEff` / `UseLowEff`，`mode` 就会变成 `0` 导致大厅锁 30fps。
- **局内战斗限帧陷阱**：进入战斗调用 `RequestBattleRate()`（RVA `0xe12de`）将 `currSetting` 切为 `RateType.Battle (0)` 后，`ApplySetting()` 读取 `SystemSetingsData::get_FrameRate()`（对应 `PlayerPrefs.GetInt("FrameRateToggle")`）：
  - `e2Frame30 (1)`、`eFrame30 (2)`、`eFrame20 (6)` -> `30 fps`（注意 `get_FrameRate` 把 `1` 和 `6` 也强制映射为 `2`，即默认 30fps！）；
  - `eFrame40 (3)` -> `40 fps`（`0x28`）；
  - `eFrame50 (4)` -> `50 fps`（`0x32`）；
  - **`eFrame60 (5)` -> `60 fps`（`0x3c`）**；
  - `eFrame20new (7)` -> `20 fps`（`0x14`）。
- 结论：只要未在设置页手动点选高帧率或存档重置，局内战斗就会默认锁在 30fps。

## 6. 精确、低风险 C# IL 补丁设计方案（`Mono.Cecil` 规范，不触碰根目录 APK）

本方案与仓库现有 `Mono.Cecil` 补丁体系完全同构，所有修改均为**短方法体直返或单指令常量替换**，不改变任何类的字段布局与方法签名，零序列化兼容风险。

### 6.1 原版 HD 地图包还原与防缓存冲突设计（必做配套）

由于 `EnsureEmbeddedHdResources()` 与 `HDSceneController::GetHDScenePackage()` 硬编码了 `"HDScenes_92f25a2d.unity3d"` 及内嵌资源 `'qmcs.hd.HDScenes.unity3d'`，还原 V54 原版地图（SHA-256 前 8 位 `afc8dab5`）时应同步执行以下两步：

1. **替换两处存储**：
   - 将 APK 中 `assets/Res/HDScenes.unity3d` 替换为 V54 原版 `HDScenes.unity3d`（`54,153,897` 字节）；
   - 使用 `Mono.Cecil` 将 `Assembly-CSharp.dll` 的 `Module.Resources` 中名为 `"qmcs.hd.HDScenes.unity3d"` 的 `EmbeddedResource` 替换为 V54 原版 `HDScenes.unity3d` 字节流（此举还能让 `Assembly-CSharp.dll` 体积从 `140.85 MB` 直接减小 `41.80 MB` 至 `99.05 MB`！）。
2. **更新释放文件名以击穿旧魔改缓存**：
   - 在 `IIPSVersionUpdate::EnsureEmbeddedHdResources()`（`IL_0021`）与 `HDSceneController::GetHDScenePackage(string)`（`IL_0010`、`IL_0026`、`IL_003c`）中，将字符串常量 `"HDScenes_92f25a2d.unity3d"` 统一替换为 `"HDScenes_afc8dab5.unity3d"`（也可直接简化 `GetHDScenePackage` 对三个 HD 场景统一返回 `"HDScenes_afc8dab5.unity3d"`）。
   - 同时在 `EnsureEmbeddedHdResources()` 释放前顺带清理旧文件：若存在旧的 `"HDScenes_92f25a2d.unity3d"` 可调用 `File.Delete` 回收约 96MB 用户空间（可选）。

### 6.2 强制开启原版 HD 场景 + 最高画质 + 原生分辨率 + 60fps 的 5 处精确 IL 补丁

#### 补丁点 1：锁定 `PictureToggle = 3`（强制启用 HD 场景路由与超清画质档）
- **目标方法**：`System.Int32 SystemSetingsData::get_PictureToggle()`（RVA `0x1ecb9c`）
- **风险评估**：极低。无论 `PlayerPrefs` 是否初始化或玩家误触设置开关，恒返回 `3`，确保 `LevelDataBase::GetMapFileName` 100% 路由至 `moba_HD` / `moba3_HD` / `moba5_HD`，且 `ApplyPictureToggle()` 100% 进入 `UseHighEff()`。
- **替换后完整 IL**：
  ```cil
  .maxstack 1
  IL_0000: ldc.i4.3
  IL_0001: ret
  ```

#### 补丁点 2：废除安卓硬件评分歧视与动态掉帧降级，全局锁定 `UseHighEff`
- **目标方法 A**：`System.Int32 MAMI.LODManager::GetLodLevel()`（RVA `0xc870c`）
  - **作用**：消除 Android `<= 3500` 判低配与未知现代 GPU 归零问题，恒返回高配档位 `1`。
  - **替换后完整 IL**：
    ```cil
    .maxstack 1
    IL_0000: ldc.i4.1
    IL_0001: ret
    ```
- **目标方法 B**：`System.Void MAMI.LODManager::UseMiddleEff()`（RVA `0xc8d04`）、`System.Void MAMI.LODManager::UseLowEff()`（RVA `0xc8d7c`）与 `System.Void MAMI.LODManager::AutoLOD()`（RVA `0xc87de`）
  - **作用**：任何代码路径（含未初始化状态或战斗自动 LOD 重置）尝试切入中/低/自动掉帧降级模式时，全部转发给 `this.UseHighEff()`，彻底杜绝 `"scene/scene_lod0"` 高模景观节点被 `Destroy` 销毁、杜绝 `QualitySettings` 跌回 `Fastest` 半分辨率贴图、杜绝 `Shader.globalMaximumLOD` 跌回 `210`。
  - **替换后完整 IL（三处方法体相同）**：
    ```cil
    .maxstack 1
    IL_0000: ldarg.0
    IL_0001: call instance void MAMI.LODManager::UseHighEff()
    IL_0006: ret
    ```

#### 补丁点 3：锁定局内与大厅全局 60fps（含默认帧率档位同步）
- **目标方法 A**：`Moba.SystemSetingsConstant/FrameRateType SystemSetingsData::get_FrameRate()`（RVA `0x1ed2a8`）
  - **作用**：让设置界面与逻辑层读取到的帧率枚举恒为 `FrameRateType.eFrame60 (5)`。
  - **替换后完整 IL**：
    ```cil
    .maxstack 1
    IL_0000: ldc.i4.5
    IL_0001: ret
    ```
- **目标方法 B**：`System.Void MAMI.RefreshRateCtrl::ApplySetting()`（RVA `0xe1218`）
  - **作用**：无论处于 `UIRate`（大厅选人/主界面）还是 `Battle`（局内对战），也无论 `mode` 为何值，统一执行 `Application.targetFrameRate = 60`。
  - **替换后完整 IL**：
    ```cil
    .maxstack 1
    IL_0000: ldc.i4.s 60
    IL_0002: call void [UnityEngine]UnityEngine.Application::set_targetFrameRate(int32)
    IL_0007: ret
    ```

#### 补丁点 4：原生物理分辨率确认与加固
- **目标方法**：`System.Void Resolution::ResetScreen()`（RVA `0xcc110`）
- **现状与加固**：V55 当前 `IL_0013` 已为 `ldc.i4 2147483647`，已等效跳过 720p 降采样并调用 `Screen.SetResolution(w, h, true)` + `LODManager.SetCamRTSize(w, h)`。若基于未打该补丁的母包构建，只需保持 `IL_0013` 为 `ldc.i4 2147483647`（或直接删去平台/宽高比分支直达 `IL_0055`）即可确保 100% 原生物理分辨率渲染。

#### 补丁点 5（进阶可选，超越当年苹果版 HD 画质）：解锁全局强制各向异性过滤与 4x MSAA
由于 `UnityEngine.dll` 裁剪了 `QualitySettings` 属性 Setter，可通过以下任一零风险方式突破原版 iOS `Fantastic` 档也未开启的各向异性过滤（AF）与硬件抗锯齿（MSAA）：
1. **`assets/bin/Data/mainData` 定长二进制补丁（推荐，零代码开销）**：
   - 定位 `mainData` 偏移 `609,728` 处的 `QualitySettings` 对象（长度 `160` 字节不变）：
     - 将初始 `m_CurrentQuality`（偏移 `609,728`）从 `0` 改为 `1`（启动第一帧即生效 `Fantastic`，无需等 `LODManager` 初始化）；
     - 在 `[1] Fantastic` 条目（字段起始偏移 `609,812`）中：
       - `shadowResolution`（`+8`，偏移 `609,820`）：`0 (Low)` -> `2 (High)`；
       - `shadowDistance`（`+20`，偏移 `609,832`）：`20.0f` (`0x41a00000`) -> `35.0f` (`0x420c0000`)；
       - `anisotropicFiltering`（`+32`，偏移 `609,844`）：`0 (Disable)` -> `2 (ForceEnable)`（驱动层对所有地面/建筑贴图强制开启各向异性过滤，彻底消除斜视角远处糊感）；
       - `antiAliasing`（`+36`，偏移 `609,848`）：`0` -> `4`（开启移动 GPU Tile-Based 4x MSAA，英雄与防御塔边缘平滑锐利）。
2. **或纯 C# IL 贴图遍历增强**：在场景加载完成回调（如 `LODManager::NotifySceneEffect`）中调用 `UnityEngine.Resources.FindObjectsOfTypeAll(typeof(Texture))` 对所有 `Texture` 调用 `UnityEngine.Texture::set_anisoLevel(9)`（该方法在 `UnityEngine.dll` 中完整保留）。
