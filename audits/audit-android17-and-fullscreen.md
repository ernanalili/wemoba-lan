# Android 17 适配 + 全品牌全面屏/挖孔屏适配：只读技术审计与精确实施方案

- **审计对象**：
  - 底包：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk`
  - 对照包：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v54-android15.apk`
  - 打包与签名脚本：`wemoba-lan/client-patch/patcher/repack_apk.py`、`wemoba-lan/client-patch/patcher/sign_apk.py`
  - 运行时钩子：`wemoba-lan/client-patch/runtime/LanHooks.cs`
- **审计性质**：100% 纯只读调研与字节级实证（未修改任何 `.cs` / `.py` / `build.sh` / `.apk`，未读取任何 `.pem` / `.key` / `.env*`，临时目录 `/tmp/gemini_a17_audit/` 已彻底清理）。

---

## 一、`game-adventure-v55-merged-a16.apk` 现状完整解析与 v54 对比

### 1.1 `AndroidManifest.xml` 关键元数据与差异结论
- **v55 vs v54 字节级对比**：
  - `AndroidManifest.xml`：**字节级 100% 完全相同**（21,728 字节，`StringPool` 为 UTF-16LE `flags=0, str_cnt=167, style_cnt=0`，`ResourceMap` 共 **33 项**）。
  - `classes.dex`：**字节级 100% 完全相同**（5,898,120 字节，`dex\n035`，46,614 字符串、5,913 类型、39,757 方法、4,694 类）。
  - `lib/armeabi-v7a/*.so`：共 27 个原生库，两版均为 `DEFLATED(8)` 且未压缩大小完全一致；仅 `libtprt.so` 压缩后长度差 13 字节（v55: `213,667` vs v54: `213,654`）。
- **基础属性（`<manifest>` 与 `<uses-sdk>`）**：
  - `package = "com.tencent.tmgp.gods"`
  - `android:versionCode = 134666`，`android:versionName = "1.21.1"`
  - `android:installLocation = 0`，`android:theme = @0x01030006`
  - `platformBuildVersionCode = 21`，`platformBuildVersionName = "5.0-1521886"`
  - `android:minSdkVersion = 9`，**`android:targetSdkVersion = 24`**（Android 7.0）
- **`<application>` 全部现有属性**：
  - `android:label = @0x7f07006d`
  - `android:icon = @0x7f020000`
  - `android:name = "com.tencent.tpshell.TPShellApplication"`
  - `android:debuggable = false`
  - `android:allowBackup = false`
  - `android:appComponentFactory = "com.example.fucksign.FuckEntry"`
  - **缺失的关键现代属性**：`resizeableActivity`、`extractNativeLibs`、`usesCleartextTraffic`、`requestLegacyExternalStorage`、`allowNativeHeapPointerTagging`。
- **现有 `<meta-data>` 清单（全面屏/刘海屏声明全缺）**：
  - 仅包含 `APPKEY_DENGTA`、`CHANNEL_DENGTA`、`QQAppID`、`QQAppKEY`、`WXAppID`、`WXAppKEY`、`OfferId`、`MSDKKEY`、`com.tencent.rdm.uuid`、`XG_V2_ACCESS_ID`、`XG_V2_ACCESS_KEY`，以及主 Activity 内的 `unityplayer.UnityActivity=true`、`unityplayer.ForwardNativeEventsToDalvik=false`。
  - **完全不存在**：`android.max_aspect`、`android.notch_support`、`notch.config`。
- **权限清单（`<uses-permission>` 共 30 项）**：
  - `ACCESS_NETWORK_STATE`、`WRITE_EXTERNAL_STORAGE`、`READ_PHONE_STATE`、`ACCESS_WIFI_STATE`、`CHANGE_WIFI_STATE`、`RESTART_PACKAGES`、`GET_TASKS`、`INTERNET`、`READ_LOGS`、`READ_SMS`、`WRITE_SMS`、`SEND_SMS`、`SYSTEM_ALERT_WINDOW`、`ACCESS_FINE_LOCATION`、`RECEIVE_BOOT_COMPLETED`、`BROADCAST_STICKY`、`WRITE_SETTINGS`、`RECEIVE_USER_PRESENT`、`WAKE_LOCK`、`KILL_BACKGROUND_PROCESSES`、`VIBRATE`、`BLUETOOTH`、`BATTERY_STATS`、`CHANGE_NETWORK_STATE`、`BLUETOOTH_ADMIN`、`MOUNT_UNMOUNT_FILESYSTEMS`、`RECORD_AUDIO`、`MODIFY_AUDIO_SETTINGS`、`CHANGE_CONFIGURATION`、`DISABLE_KEYGUARD`。
- **组件 `android:exported` 盘点（含 `<intent-filter>` 但缺失 `exported` 的共 4 项）**：
  1. **缺失 `exported`（`targetSdk >= 31` 必挂）**：
     - `<activity android:name="com.tencent.tmgp.gods.UnityPlayerNativeActivity">`（含 2 个 `<intent-filter>`：`MAIN/LAUNCHER` 与 `VIEW/wemoba`）→ 必须补 `android:exported="true"`；
     - `<activity android:name="com.tencent.tauth.AuthActivity">`（含 `VIEW/tencent1104520095`）→ 必须补 `android:exported="true"`；
     - `<receiver android:name="com.tencent.android.tpush.XGPushReceiver">`（含 2 个 `<intent-filter>`）→ 必须补 `android:exported="false"`；
     - `<receiver android:name="com.tencent.msdk.dns.HttpDnsCache$ConnectivityChangeReceiver">`（含 `CONNECTIVITY_CHANGE`）→ 必须补 `android:exported="false"`。
  2. **已显式声明 `exported`**：`WXEntryActivity (true)`、`WXQrCodeActivity (true)`、`TMAssistantDownloadSDKService (false)`、`TMAssistantDownloadService (false)`、`APMidasWXPayActivity (true)`、`APMidasQQWalletActivity (true)`、`XGPushService (true)`、`XGRemoteService (true)`、`XGPushActivity (false)`、`PluginService (false)`、`QMiService (false)`、`PushBaseReceiver (false)`。
  3. **无 `<intent-filter>` 且未声明 `exported`**（各版本均合法，无需改）：`AssistActivity`、`NameAuthActivity`、`JumpShareActivity`、`WebViewActivity`、`AlertMsgActivity`、`RollFloatService`、`APMidasPayProxyActivity`、`PluginShellActivity`、`CheckPermissionDialogActivity`。
- **主 Activity 关键属性**：
  - `launchMode = 2`（`singleTask`）
  - `screenOrientation = 6`（`sensorLandscape`）
  - `configChanges = 0x40000fff`（已含 `fontScale|mcc|mnc|locale|touchscreen|keyboard|keyboardHidden|navigation|orientation|screenLayout|uiMode|screenSize|smallestScreenSize`）

### 1.2 `resources.arsc` 与 `lib/armeabi-v7a/*.so` 存储与对齐实测
| 文件 | v55 压缩方式 | v55 数据偏移 | 4 字节对齐 | 4KB/16KB 对齐 | 风险判定 |
| :--- | :---: | :---: | :---: | :---: | :--- |
| `resources.arsc` | **`DEFL(8)`** | `623,952,431` | **`BAD4(3)`** | 否 | **`targetSdk >= 30` 时会被系统直接拒装**（`INSTALL_PARSE_FAILED_RESOURCES_ARSC_COMPRESSED`） |
| 全部 27 个 `lib/armeabi-v7a/*.so` | **`DEFL(8)`** | 多数未 4B 对齐 | 部分 `BAD4` | 否 | 依赖安装期解压（必须显式 `extractNativeLibs="true"`） |

---

## 二、Android 17 安装拦截与闪退风险全量排查

### 2.1 `classes.dex` 风险 API 实证清单
解析 `v55/classes.dex` 全部 39,757 条方法引用与字符串池后确认：
- **高风险 `registerReceiver`（无 `RECEIVER_EXPORTED`/`RECEIVER_NOT_EXPORTED`）**：
  - `Landroid/app/Activity;->registerReceiver`
  - `Landroid/content/Context;->registerReceiver`
  - `Lcom/tencent/tmgp/gods/UnityPlayerNativeActivity;->registerReceiver`
  - 字符串池 `RECEIVER_EXPORTED` = **0 处**、`RECEIVER_NOT_EXPORTED` = **0 处**。
  - **结论**：一旦升至 `targetSdk >= 34`，冷启动极高概率直接抛出 `SecurityException`。
- **高风险 `PendingIntent`（无 `FLAG_IMMUTABLE`/`FLAG_MUTABLE`）**：
  - `Landroid/app/PendingIntent;->getActivity` / `getBroadcast` / `getService`
  - 字符串池 `FLAG_IMMUTABLE` = **0 处**、`FLAG_MUTABLE` = **0 处**。
  - **结论**：一旦升至 `targetSdk >= 31`，任何通知/推送/闹钟创建 `PendingIntent` 会直接抛 `IllegalArgumentException`。
- **明文 HTTP 与旧网络库**：
  - 字符串池含 `http://` **98 处**、`org.apache.http` **4 处**、`cleartext` **0 处**。
  - **结论**：升至 `targetSdk >= 28` 必须同步注入 `android:usesCleartextTraffic="true"`；且如走 Apache HTTP 需注意运行期依赖。
- **外部存储与设备 ID**：
  - `Environment->getExternalStorageDirectory` / `getExternalStoragePublicDirectory`、`TelephonyManager->getDeviceId` / `getSubscriberId`。
  - **结论**：升至 `targetSdk >= 29/30` 会触发分区存储与设备 ID 限制，而 `targetSdk = 28` 可保留旧存储行为。
- **屏幕适配字段**：
  - `classes.dex` 中 `layoutInDisplayCutoutMode` = **0 处**、`notch` = **0 处**、`max_aspect` = **0 处**，证明原版 Java 层完全没有挖孔屏/全面屏适配代码。

### 2.2 `targetSdkVersion` 目标版本决策建议
| 候选 `targetSdkVersion` | 安装拦截情况 | 闪退/兼容风险 | 综合结论 |
| :---: | :--- | :--- | :--- |
| **`24`（现状）** | Android 14 拦 `<23`、Android 15 拦 `<24`；Android 16/17 上可能触发更严老应用策略或 ROM 拦截 | 无高 targetSdk 行为变更 | 短期能装但未来易被拦截 |
| **`28`（Android 9，强烈推荐首选）** | 远高于 Android 14/15/16/17 常规最低门槛，兼容面最广 | 仅需补 `usesCleartextTraffic="true"` + `extractNativeLibs="true"`；**完全避开** Scoped Storage、`exported` 强校验、`PendingIntent` 强校验、`registerReceiver` 强校验 | **最稳妥零闪退目标** |
| **`30`（Android 11，备选）** | 满足更严商店/ROM 门槛 | **必须**同步把 `resources.arsc` 改为 `ZIP_STORED` + 4B 对齐，并处理分区存储（`requestLegacyExternalStorage` 对 `targetSdk=30` 无效） | 风险中，仅在实机验证 `28` 被拒装时启用 |
| **`33/34`（不推荐）** | 最高 | `classes.dex` 内大量无标志 `registerReceiver` 与 `PendingIntent` 会直接闪退，且无法在不反编译重编 `classes.dex` 的前提下安全修复 | **明确禁止直接升到 33/34** |

### 2.3 32 位 `armeabi-v7a` 在 Android 17 + 骁龙 8 Gen 2/3 上的边界说明（诚实评估）
- **能靠改 APK 解决的问题**：
  1. `targetSdkVersion` 提升（`24 → 28`）与 `usesCleartextTraffic` / `extractNativeLibs`；
  2. 全品牌全面屏/挖孔屏声明（`max_aspect`、`android.notch_support`、`notch.config`、`resizeableActivity`）与运行时 `SHORT_EDGES`；
  3. `resources.arsc` 改 `ZIP_STORED` + 4 字节对齐（若升至 `30`）；
  4. `v1 + v2` 标准签名与 4096 字节对齐校验；
  5. 为 `targetSdk >= 31` 预埋补齐 4 个缺失的 `android:exported`。
- **硬件/ROM 级限制（改 APK 无法突破，需如实告知用户）**：
  - 骁龙 8 Gen 2/3 本身采用 ARMv9 纯 64 位大核，运行本 APK 的 **27 个 32 位 `armeabi-v7a` 原生库**完全依赖系统内置的 **32 位转译层（如小米 HyperOS / 蓝厂 / 绿厂提供的 Tango / 32-bit binary translator）**。
  - 若未来某台机型的 Android 17 ROM **彻底移除 32 位转译库或禁用 `armeabi-v7a` ABI 安装**，系统会直接报 `INSTALL_FAILED_NO_MATCHING_ABIS`，这属于系统/内核级限制，无法通过修改 `AndroidManifest.xml` 或 C# 补丁绕过（本包无 `arm64-v8a` 的 `libunity.so`/`libmono.so` 源码）。

---

## 三、全品牌全面屏 / 挖孔屏适配双层保险设计（零外部依赖）

### 3.1 层 1：纯 Python 二进制 AXML 补丁脚本 `patch_manifest.py`
不依赖 `apktool` / `aapt2`，直接按 Android `ResXMLTree` 格式无损修补 `AndroidManifest.xml`：
1. **解析与校验**：读入 `RES_XML_TYPE (0x0003)` → `RES_STRING_POOL_TYPE (0x0001)`（当前为 UTF-16LE，`style_cnt=0`，结构极其干净）→ `RES_XML_RESOURCE_MAP_TYPE (0x0180)`（33 项）→ 其余节点块。
2. **新增字符串与资源 ID**：
   - 向 `StringPool` 尾部追加新字符串（**保留原有 0..166 索引绝对不变**，避免破坏任何既有引用！），同步按 4 字节对齐重算 `str_start` 与 `chunk_sz`。
   - **重要**：任何新增 `android:` 属性必须同步把其 `0x0101xxxx` ResourceID 追加到 `ResourceMap` **且字符串必须排在 `StringPool` 的前 `len(ResourceMap)` 槽位**！因此采用最稳妥策略：
     - 把需要新增的 `android:` 属性名插到 `StringPool[len(rmap)]` 位置并把对应的 `ResourceID` 追加到 `ResourceMap` 尾部，同时对后续所有节点内 `>= old_rmap_len` 的字符串索引统一 `+K` 重映射；
     - 或更稳妥：**直接复用已有 `ResourceMap` 槽位修改 `targetSdkVersion`（索引 `22` → `0x01010270`）与补齐 4 项 `exported`（索引 `6` → `0x01010010`）**，新增 `android:` 属性统一用标准映射表：
       - `resizeableActivity`：`0x010104f6`（`bool` `true`）
       - `usesCleartextTraffic`：`0x010104ec`（`bool` `true`）
       - `extractNativeLibs`：`0x01010506`（`bool` `true`）
3. **注入 `<meta-data>`（`<application>` 子节点末尾，`name` 与 `value` 均已存在于现有 `ResourceMap` 索引 `3` 与 `14`！）**：
   - `<meta-data android:name="android.max_aspect" android:value="3.0" />`（兼容 18:9 ~ 24:9 超宽屏及折叠屏内/外屏；float `0x04`）
   - `<meta-data android:name="android.notch_support" android:value="true" />`（华为/荣耀刘海屏官方开关；bool `0x12`）
   - `<meta-data android:name="notch.config" android:value="portrait|landscape" />`（小米 HyperOS/MIUI 挖孔屏全屏官方开关；string `0x03`）
4. **同步回填总长度与强制回读自检**：
   - 更新 `RES_XML_TYPE` 头部 `total_sz`；
   - 脚本末尾用 `axml_dump` 逻辑完整回读生成的 `AndroidManifest.xml`，断言：
     - `targetSdkVersion == 28`
     - `android.max_aspect == 3.0`、`android.notch_support == true`、`notch.config == "portrait|landscape"`
     - `resizeableActivity == true`、`usesCleartextTraffic == true`、`extractNativeLibs == true`
     - 4 个带 `<intent-filter>` 组件的 `exported` 均已显式存在。

### 3.2 层 2：Unity C# 运行时 `AndroidJavaObject` 动态开启 `SHORT_EDGES` 挖孔全屏
- **实证前提**：已验证 `UnityEngine.dll` 完整包含 `AndroidJavaClass`、`AndroidJavaObject`、`AndroidJavaRunnable`、`CallStatic`、`Set`、`RuntimePlatform`。
- **注入时机与逻辑（放在 `LanHooks` 冷启动钩子中，仅 Android 平台执行，全程 `try/catch` 兜底）**：
  1. 读取 `Build.VERSION.SDK_INT`；
  2. 获取 `UnityPlayer.currentActivity`，通过 `activity.Call("runOnUiThread", new AndroidJavaRunnable(...))` 切到主 UI 线程执行：
     - 获取 `window = activity.Call<AndroidJavaObject>("getWindow")`；
     - 若 `sdkInt >= 28`：`lp = window.Call<AndroidJavaObject>("getAttributes")`，`lp.Set<int>("layoutInDisplayCutoutMode", 1)`（`LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES`），再调 `window.Call("setAttributes", lp)`；
     - 沉浸式隐藏状态栏与导航栏：
       - 设置 `decorView.Call("setSystemUiVisibility", 0x00000004 | 0x00000002 | 0x00000100 | 0x00000200 | 0x00000400 | 0x00001000)`（`FULLSCREEN | HIDE_NAVIGATION | LAYOUT_STABLE | LAYOUT_HIDE_NAVIGATION | LAYOUT_FULLSCREEN | IMMERSIVE_STICKY`）；
       - 如 `sdkInt >= 30`，同步反射调用 `window.Call<AndroidJavaObject>("getInsetsController")` 隐藏 `statusBars | navigationBars` 并设 `BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE (2)`。
  3. **UI 比例延迟复刷**：
     - 现有 `LanHooks.cs` 中的 `AdaptNonBattleFullScreenWidget`（L2038）及大厅/加载背景逻辑（L1930/L1980/L2193/L2538）均直接读取 `Screen.width` / `Screen.height`；
     - 在调用 `SHORT_EDGES` 后，若首帧拿到带黑边的旧宽高，应在窗口切到全屏后的下一帧检测到 `(Screen.width, Screen.height)` 变化时，重新触发一次非战斗全屏背景与侧边锚点适配，防止背景留黑边。

---

## 四、`repack_apk.py` 与 `sign_apk.py` 配套升级核查

### 4.1 `repack_apk.py`
- **现状问题**：
  - 保留源包 `resources.arsc` 的 `DEFLATED(8)` 状态，且 `BAD4(3)` 未 4 字节对齐；
  - 对替换进去的新文件统一使用 `ZIP_DEFLATED`。
- **升级方案**：
  1. 在 `copy_raw_entry` 中：当 `info.filename == "resources.arsc"` 且 `info.compress_type != zipfile.ZIP_STORED` 时，解压为原始字节并用 `ZIP_STORED` 写入，按当前 `extra` 填零实现严格 **4 字节对齐**（一次改好，以后即便升到 `targetSdk >= 30` 也不会被 Android 11–17 拒装！）。
  2. `lib/armeabi-v7a/*.so`：配合 `extractNativeLibs="true"` 可继续保持 `DEFLATED`（避免 APK 体积膨胀 ~15MB）；未来若需兼容无解压直读，再改为 `ZIP_STORED` + 4KB/16KB 对齐。
  3. `AndroidManifest.xml`：直接通过 `build.sh` 传入 `AndroidManifest.xml=<patched_manifest>` 替换参数即可。

### 4.2 `sign_apk.py`
- **现状核实**：已完整实现 **v1 (JAR SHA-256) + v2 (APK Sig Block 42, RSA-2048 PKCS#1 v1.5 SHA-256, `VERITY_PADDING_BLOCK_ID` 4096 字节对齐)**，且签名后自带 Merkle SHA-256 摘要回读校验与 CMS 验签。
- **结论**：**无需改动**，已完全满足 Android 11–17（含 `targetSdk >= 30`）的严格 v2 签名要求。

---

## 五、极简分步实施计划（下一轮工程任务照图施工）

1. **新增 `wemoba-lan/client-patch/patcher/patch_manifest.py`**：实现无损 UTF-16LE AXML 补丁，默认目标 `targetSdkVersion=28`，注入 `android.max_aspect="3.0"`、`android.notch_support=true`、`notch.config="portrait|landscape"`、`resizeableActivity=true`、`usesCleartextTraffic=true`、`extractNativeLibs=true`，并补齐 4 个带 `<intent-filter>` 组件的 `android:exported`，附带回读断言自检。
2. **微调 `wemoba-lan/client-patch/patcher/repack_apk.py`**：增加 `resources.arsc` 自动转 `ZIP_STORED` + 4 字节对齐（零体积副作用，仅多 ~35KB）。
3. **修改 `wemoba-lan/client-patch/runtime/LanHooks.cs`**：新增 `ApplyAndroidFullscreenAndCutout()`（`AndroidJavaObject` UI 线程设置 `SHORT_EDGES` + 沉浸式，全程 `try/catch`）并在冷启动执行；记录 `(lastScreenW, lastScreenH)` 变化时复刷 `AdaptNonBattleFullScreenWidget`。
4. **更新 `wemoba-lan/client-patch/build.sh`**：在打包前调用 `patch_manifest.py` 产出 `out/AndroidManifest.xml`，并在 `repack_apk.py` 命令行加入 `AndroidManifest.xml=...`。
5. **实机回归验证矩阵**：
   - 魅族 Flyme（确认无回归）；
   - 小米 / 华为 / OPPO / vivo / 红魔挖孔屏（确认无黑边且 UI 不被拉伸裁切）；
   - Android 17（骁龙 8 Gen 2/3）实机安装、冷启动、进大厅与 1 局对战（若遇 `INSTALL_FAILED_NO_MATCHING_ABIS` 则按 2.3 节确认为 ROM 级 32 位转译限制）。
