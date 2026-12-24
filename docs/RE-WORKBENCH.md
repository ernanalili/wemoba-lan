# 《全民超神》(WeMOBA) 逆向工作台与云端快速发布指南 (`RE-WORKBENCH.md`)

本文档面向所有 **0 轮上下文新开的 Gemini 工作窗口**，提供本地静态逆向三件套（全量反编译 C# 源码库、毫秒级 IL XRef SQLite 索引、非代码资产 JSON 导出库）与「第 2 档：腾讯云 15 秒原地合包 + HTTP Range 断点续传直链发布」的精确路径、标准命令流，以及 `client-patch/build.sh` 的静态瓶颈拆解与缓存增量构建提案。

---

## 1. 工作区全景路径与安全红线

- **顶层工作目录**：`/Users/xianjuchuxiawushuiqi/全民超神`
  - 唯一只读合成底盘：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk` (`762,143,933` bytes)
  - 官方 V54 冬日节主页源包（只读提取 `sharedassets4.assets.split0/1`）：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v54-android15.apk` (`581,028,678` bytes)
  - 官方原版高清战斗地图包（只读，`HD_MAP_MODE=orig` 默认）：`/Users/xianjuchuxiawushuiqi/全民超神/qmcs.hd.HDScenes.unity3d` (`54,153,897` bytes, SHA-256 `afc8dab5df4a6319cb3c6556f773cc57a7001ffb0e2820142098fe04de956435`)
- **主代码仓库**：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan`
  - 客户端补丁与运行时源码：`wemoba-lan/client-patch/`（`runtime/*.cs`、`patcher/WemobaPatcher.cs`、`build.sh`）
  - 联机帧同步服务端：`wemoba-lan/server/`
  - 全量反编译参考源码（只读，已 `.gitignore`）：`wemoba-lan/ref-decompiled-cs/`
  - 静态 IL 交叉引用索引库（只读，已 `.gitignore`）：`wemoba-lan/ref-xref.sqlite`
  - 非代码资产解包产物（只读，已 `.gitignore`）：`wemoba-lan/ref-assets-dump/`
  - 工具链脚本目录：`wemoba-lan/tools/`

### 必须遵守的安全红线
1. **零私钥泄露**：严禁读取、打印、提交或向云端上传任何 `*.pem`、`*.key`、`.env*`、`*.jks`、`*.keystore` 文件。云端 APK 签名密钥由云端 `sign_apk.py` 首次运行在 `/home/ubuntu/wemoba-apk-builder/keys/`（权限 `700`）本地自动生成。
2. **底包严格只读**：严禁原地修改顶层目录下的原始 `.apk` 与 `.unity3d` 文件。
3. **帧同步确定性门禁**：一切进入 15Hz 战斗逻辑帧的代码严禁使用 `UnityEngine.Time.time` / `realtimeSinceStartup` / `ServerTime.CurrentTime` / 浮点三角函数，所有客户端改动必须通过 `client-patch/build.sh` 的 5 道静态门禁（Gate 1a/1b/1c、Gate 2、Gate 3）。

---

## 2. 逆向工具一：全量反编译 C# 源码库 (`ref-decompiled-cs/`)

- **精确路径**：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-decompiled-cs/`
  - `ref-decompiled-cs/Assembly-CSharp/`：主逻辑程序集反编译源码
  - `ref-decompiled-cs/Assembly-CSharp-firstpass/`：插件与基础库（TDR、基础网络/辅助类等）反编译源码
  - 规模：共 **5,620 个 `.cs` 文件**（约 `166 MB`）。

### 最佳实践原则
- **不要直接对 166 MB 目录盲跑全量正则 `grep`**（耗时长且容易漏掉编译器生成闭包/状态机或跨命名空间同名方法）。
- **标准两步法**：
  1. 先用下方 `tools/query_xref.py` 在 **5~15 毫秒**内从 IL 级精确查出方法调用链、字段读写点或字符串常量引用，直接拿到输出的 `ref-decompiled-cs/.../*.cs:行号`；
  2. 再对锁定的单个 `.cs` 文件按行号精确阅读上下文。

---

## 3. 逆向工具二：毫秒级 IL 交叉引用索引 (`ref-xref.sqlite` + `tools/query_xref.py`)

直接基于底包 `Assembly-CSharp.dll` 与 `Assembly-CSharp-firstpass.dll` 的 Mono.Cecil IL 指令构建，连匿名委托闭包（`enclosing_method`）、属性 getter/setter、虚调用与常量字段均完整建立索引，并自动映射到 `ref-decompiled-cs/` 下的相对 `.cs` 文件路径。

- **数据库路径**：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-xref.sqlite`
  - 规模：`172.52 MB`｜`6,906` 个类型（映射 `5,618` 个 `.cs`）｜`57,828` 个方法｜`48,967` 个字段｜`267,189` 条调用边｜`250,393` 条字段读写边｜`36,670` 条字符串引用。
- **查询工具**：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/tools/query_xref.py`
- **索引重建工具**（仅底包更换时需运行一次，耗时 ~6.8 秒）：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/tools/build_xref_db.cs`

### 常用高频查询命令（在 `wemoba-lan/` 目录下执行）

```bash
cd /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan

# 1) 查看数据库统计概览
python3 tools/query_xref.py stats

# 2) 查谁调用了某个方法（--depth N 向上追溯多跳调用链，--line 附带 .cs 精确行号）
python3 tools/query_xref.py callers "BattleHero::GetRecoverTime" --depth 2 --line

# 3) 查某个方法内部调用了哪些方法（--app-only 过滤掉 System.* / UnityEngine.* 噪音）
python3 tools/query_xref.py callees "BattleHero::GetPVCRecoverTime" --app-only --line

# 4) 同时查看双向调用链（上游 callers + 下游 callees）
python3 tools/query_xref.py chain "ActorBehavior::SetDead" --depth 2 --app-only --line

# 5) 查某个字段的定义及全量读/写点（--access 可选 all | read | write | addr）
python3 tools/query_xref.py field "GameContext::battleTeamType" --access write --line
python3 tools/query_xref.py field "Battle::m_OpenRedTeamLogic" --access all --line

# 6) 字符串常量反查（查错误码/语言表 ID、事件名、Prefab 路径在哪些 IL 方法中被使用）
python3 tools/query_xref.py str "1016" --line
python3 tools/query_xref.py str "UI_UIModeSettingChanged" --line
python3 tools/query_xref.py str "Prefabs/UI/GamePlay" --contains --line

# 7) 查看类继承关系、派生子类、嵌套类、字段与方法签名（--summary 仅看继承头）
python3 tools/query_xref.py type "BattleHero" --summary
python3 tools/query_xref.py type "SkillListCtrl"

# 8) 需要给脚本消费时可加 --json 输出结构化 JSON
python3 tools/query_xref.py callers "PlayerOperation::SetCurAim" --line --json
```

---

## 4. 逆向工具三：非代码资产解包库 (`ref-assets-dump/` + `tools/dump_game_assets.py`)

当排查提示语 ID（如 `"1016"`）、英雄基础属性/复活/成长表、技能阶段/距离/选敌掩码表、或 NGUI 战斗 HUD 节点层级与锚点偏移时，直接查询离线导出的 JSON，无需猜测二进制结构。

- **导出脚本**：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/tools/dump_game_assets.py`
- **产物目录**：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/ref-assets-dump/`
  - `ref-assets-dump/tables/*.json`：
    - 语言表（源格式为 `GameDataMgr.TdrIni` 解析的 `[&&]` 分隔 UTF-8 键值对）
    - TDR 二进制配置表（源格式为 `RecordTable<T>.LoadTdrBin` 解析的 140 字节 `TResHead` + `record_stride` 小端定长记录，覆盖 `HeroDesc`、`SkillDesc`、`SkillPhase`、`BuffDesc` 等核心表）
  - `ref-assets-dump/hud/*.json`：
    - 核心战斗 UI Prefab 节点树、`Transform` 坐标与 NGUI `UIWidget` / `UIAnchor` 参数（覆盖 `GamePlay`、`GamePlay5V5`、`MiniMap`、`SkillRecoginze` 等）。

### 常用检索方式

```bash
cd /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan

# 若本地尚无 ref-assets-dump/，先运行只读导出脚本生成 JSON
python3 tools/dump_game_assets.py

# 检索语言表提示词 ID 或中文文案
grep -n '"1016"' ref-assets-dump/tables/*.json

# 列出已导出的全部配置表与 HUD 节点树 JSON
ls -lh ref-assets-dump/tables/ ref-assets-dump/hud/
```

---

## 5. 第 2 档极速发布：腾讯云原地合包 + HTTP Range 直链下载

### 5.1 架构原理与耗时收益
传统流程每次将 Mac 本地编好的 `679 MB` APK 全量重传云端或聊天工具传包，耗时受限于上行带宽。第 2 档「腾讯云原地合包」将不变的 ~816 MB 底盘常驻在腾讯云 `/home/ubuntu/wemoba-apk-builder/chassis/`（默认服务器 `REMOTE_HOST=ubuntu@42.194.211.103`，80 端口公网 HTTP 直达）：

1. **日常只改 `client-patch/runtime/*.cs` 时**：
   - `Assembly-CSharp.dll` 的 SHA-256 与云端 `latest/Assembly-CSharp.dll.sha256` 完全一致；
   - `tools/publish-cloud-apk.sh` **自动跳过 99 MB 的 `Assembly-CSharp.dll`**，仅上传 **~256 KB 的 `WemobaLanRuntime.dll`**（耗时 <1 秒）！
2. **修改了 `WemobaPatcher.cs` 导致 `Assembly-CSharp.dll` 变化时**：
   - 自动用 `zstd -3` 压缩传输，并在云端校验 SHA-256 后原子刷新 `latest/` 缓存。
3. **云端 ~15 秒闭环 (`tools/cloud-repack-remote.sh`)**：
   - 调用无损流式拷贝 `repack_apk.py`（未改动 ZIP 条目零重压缩直拷）+ `sign_apk.py`（v1 JAR + v2 `APK Sig Block 42` 双签名，密钥在云端 `keys/` 权限 `700` 本地生成）+ **零 Mono 依赖的完整 Gate 3 终包校验**（含 `patch_manifest.py --verify`、`resources.arsc` `ZIP_STORED` 4 字节对齐、双处 `HDScenes` 与内嵌 `.mresource` SHA-256、V54 `sharedassets4` MD5、`mainData` Fantastic 2xMSAA 画质校验）；
   - 同分区原子替换到 `dist/wemoba-lan-<tag>-signed.apk`，自动清理旧包（默认**仅保留最近 3 个版本**）。
4. **手机与云手机满速断点续传 (`tools/cloud-apk-server.py` + `wemoba-apk-dl.service`)**：
   - 监听 `0.0.0.0:80`，仅响应 `GET / HEAD /dl/<token>/<filename>.apk`（其他路径一律 `404`，日志自动脱敏口令，`keys/` 目录在 systemd 命名空间内通过 `InaccessiblePaths` 彻底不可见）；
   - 完整实现 RFC 9110 `Range: bytes=start-end` / `206 Partial Content` / `Accept-Ranges: bytes` / `If-Range`，真机浏览器与云手机 `X浏览器` 多线程分片满速下载 `679 MB` APK 不断流。

### 5.2 首次上云初始化（仅需执行一次）

```bash
cd /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan

# 1) 从 Mac 一次性同步只读底盘、V54 主页资产、默认 patched Manifest/mainData 及白名单打包脚本（自动排除所有 *.pem/*.key）
SSH_KEY=/path/to/your_ssh_key bash tools/publish-cloud-apk.sh --init-chassis

# 2) 在腾讯云 (ubuntu@42.194.211.103) 启用 80 端口 systemd 只读下载守护进程（以及可选安装 zstd）
#    sudo apt-get update && sudo apt-get install -y zstd
#    sudo cp /home/ubuntu/wemoba-apk-builder/tools/wemoba-apk-dl.service /etc/systemd/system/
#    sudo systemctl daemon-reload && sudo systemctl enable --now wemoba-apk-dl.service
```

### 5.3 日常一键增量发布命令

在 Mac 本地跑完 `client-patch/build.sh`（5 道静态门禁全绿）后，只需一行命令即可在 ~15 秒内拿到真机直链：

```bash
cd /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan

# 方式 A：直接传入本地已过门禁的 APK（脚本自动从中提取 DLL 并比对云端 SHA-256）
SSH_KEY=/path/to/your_ssh_key \
  bash tools/publish-cloud-apk.sh v7.2 client-patch/out/wemoba-lan-v1-signed.apk

# 方式 B：直接传入包含 WemobaLanRuntime.dll 与 Assembly-CSharp.dll 的构建目录
SSH_KEY=/path/to/your_ssh_key \
  bash tools/publish-cloud-apk.sh v7.2-rc1 /path/to/staging_dll_dir
```

脚本末尾会直接打印耗时拆解与带随机口令的 HTTP 下载直链（路由格式为 `/dl/<random_token>/wemoba-lan-<tag>-signed.apk`，对应公网主机 `PUBLIC_HOST`，默认 `42.194.211.103`）。

### 5.4 下载口令热轮换与运维排查
- **无重启轮换下载口令**：在云端重新写入 `/home/ubuntu/wemoba-apk-builder/dl_token.txt`（`python3 -c 'import secrets; print(secrets.token_urlsafe(18))' > /home/ubuntu/wemoba-apk-builder/dl_token.txt && chmod 600 /home/ubuntu/wemoba-apk-builder/dl_token.txt`），`cloud-apk-server.py` 基于 `st_mtime_ns` 自动热加载新口令，无需重启 `wemoba-apk-dl.service`，旧分享链接立即失效。
- **查看下载服务日志**：`sudo journalctl -u wemoba-apk-dl.service -f`（URL 中的口令段已自动脱敏为 `***`）。

---

## 6. `client-patch/build.sh` 7 阶段静态瓶颈分析与「缓存底盘增量构建」提案

> **注意**：以下为基于 `client-patch/build.sh` 现行代码的纯静态结构分析与后续优化提案，**当前未对 `client-patch/build.sh` 做任何修改**。

### 6.1 现行 `build.sh` 7 阶段逐段 I/O 与 CPU 瓶颈拆解

当前每次执行 `bash client-patch/build.sh` 均从零创建临时目录 `mktemp -d` 并在退出时整目录删除（无任何跨次缓存），其 7 个阶段的真实负载分布如下：

| 阶段 | 现行操作明细 | 涉及数据规模 | 仅改 `runtime/*.cs` 时是否重复 | 瓶颈定性 |
| --- | --- | --- | --- | --- |
| **`[1/7]` 底盘校验与解压** | 对 `54.15 MB` `HDScenes` 算 SHA-256；从 `762 MB` 底包解压 `Manifest`、`Managed/*.dll`、`mainData`；从 `581 MB` V54 包解压 `sharedassets4.split0/1` 并算 MD5 | 读取 ~1.4 GB ZIP 流，写出 ~130 MB 临时文件 | **100% 重复**（3 个输入源均为只读常量） | **中度磁盘 I/O 浪费** |
| **`[2/7]` 编译 Patcher & Public DLL** | `mcs` 编译 `300 KB` `WemobaPatcher.cs`，运行 `--prepare` 将全部类型/字段提升为 public 生成 `Assembly-CSharp-public.dll` | 读写 ~45 MB 程序集 | **90%+ 迭代重复**（未改 `WemobaPatcher.cs` 时完全不变） | **轻中度 CPU 浪费** |
| **`[3/7]` 编译 `WemobaLanRuntime.dll`** | `mcs -nostdlib -sdk:2` 编译 `client-patch/runtime/*.cs` | 产物仅 **`262,656` bytes (~256 KB)** | **必须执行**（真实增量核心，仅需 ~0.6s） | 极快，非瓶颈 |
| **`[4/7]` 应用 IL 补丁与内嵌资源** | `WemobaPatcher.exe --apply` 修改 IL 并将 `54.15 MB` `HDScenes` 写入 `.mresource`，产出 **`99.04 MB`** `Assembly-CSharp.dll`；外加 `patch_maindata.py` (`7.46 MB`)、`patch_manifest.py` (`22.8 KB`) | 写出 **`106.5 MB`** | 当 `WemobaPatcher.cs` 与被注入的 `LanHooks` 公开签名未变时，**产物 100% 字节级恒等**（ECMA-335 `AssemblyRef` 不含目标模块 MVID） | **重度内存 + 磁盘写放大** |
| **`[5/7]` Gate 1a/1b/1c + Gate 2** | `--verify-notserialized`；`monodis` 反汇编 `WemobaLanRuntime.dll` (~256 KB) **以及全量反汇编 `99.04 MB` / `57,828` 方法的 `Assembly-CSharp.dll`** 到巨型 `.il` 文本并用 Python 正则全文件扫描 `GodxLocalSkin` | 生成数百万行 `.il` 文本并全量正则匹配 | `WemobaLanRuntime.dll` 必须每次跑（<0.3s）；但未变的 `Assembly-CSharp.dll` 重复跑全量 `monodis` | **第一大 CPU 瓶颈** |
| **`[6/7]` 重打包与 v1+v2 双签名** | `repack_apk.py` 写出 `677.8 MB` `unsigned.apk`；`sign_apk.py` 逐条目解压算 v1 SHA-256，再对 `678 MB` 做 1 MB 分块 v2 Merkle 哈希并拷贝写出 `679.2 MB` `signed.apk` | 累计写出 **`~1.36 GB`**，哈希扫描 **`~1.36 GB`** | 配合云端原地合包时，Mac 本地日常迭代根本无需每次生成 680 MB 本地 APK | **第一大磁盘 I/O 瓶颈** |
| **`[7/7]` Gate 3 终包回读校验** | 从 `679.2 MB` `signed.apk` 重新解压 `HDScenes` (`54 MB`)、`Assembly-CSharp.dll` (`99 MB`)、`sharedassets4`；再跑 `--dump-mresource` 写出 `54 MB` 并重算两次 SHA-256 | 再次读写 **`~230 MB`** | 若走 `--dll-only` 交由云端 `cloud-repack-remote.sh` 执行 Gate 3，本地可省去重复解包 | **中重度磁盘 I/O 浪费** |

### 6.2 后续「缓存底盘增量构建」两步改动提案（供 `client-patch` 空闲后合入）

在不削弱任何一道静态门禁（5 道门禁 100% 等价保留）的前提下，建议对 `client-patch/build.sh` 引入持久化缓存目录 `client-patch/out/.build-cache/`（已被 `client-patch/out/` 的 `.gitignore` 规则自动忽略）与 `--dll-only` 模式：

1. **缓存层 A：底盘与静态补丁持久化缓存（消除 `[1/7]` 与不变的 `[2/7]`）**
   - 以 `(BASE_APK mtime+size, V54_APK mtime+size, TARGET_HDSCENES sha256)` 生成缓存指纹 `chassis.stamp`：首次解压后将 `base/Managed/*.dll`、`v54/sharedassets4.assets.split0/1` 常驻于 `out/.build-cache/chassis/`，后续构建直接只读复用（0 秒跳过 1.4 GB ZIP 解压）。
   - 以 `(patch_manifest.py sha256)` 与 `(patch_maindata.py sha256)` 缓存 `AndroidManifest.xml` 与 `mainData`。
   - 以 `(WemobaPatcher.cs sha256)` 缓存 `WemobaPatcher.exe` 与 `Assembly-CSharp-public.dll`：日常只改 `runtime/*.cs` 时直接跳过 `[2/7]`。

2. **缓存层 B：基于公开 Hook 签名指纹的 `Assembly-CSharp.dll` 与 Gate 2 增量复用（消除 `[4/7]` 与 `[5/7]` 的 99 MB 重复反汇编）**
   - 对 `WemobaLanRuntime.dll` 跑 `monodis --typedef --method`（或由 `WemobaPatcher.exe` 提取 `LanHooks` / `WemobaLanBootstrap` 的公开方法签名表）计算 `hook_abi.sha256`。
   - 若 `(WemobaPatcher.cs sha256, TARGET_HDSCENES sha256, hook_abi.sha256)` 与上次缓存一致：
     - 直接复用缓存中**已通过 Gate 1a/1b/1c/Gate 2 校验**的 `Assembly-CSharp.dll`（其 SHA-256 保持恒定，确保后续 `publish-cloud-apk.sh` 100% 命中腾讯云 `latest/` 缓存，只传 256 KB！）；
     - `[5/7]` **仅对本次新编出的 `WemobaLanRuntime.dll` 执行全套 Gate 1b + Gate 1c + Gate 2 `monodis` 全量反汇编与 `OnGUI`/密钥扫描**（耗时 <0.4 秒）。
   - 一旦 `WemobaPatcher.cs` 或跨模块调用签名发生变化，自动失效缓存并完整重跑 `--apply` + Gate 1a + `Assembly-CSharp.dll` 全量 `monodis`。

3. **快速发布开关：`BUILD_MODE=dll-only`（或 `--dll-only`）直连 `publish-cloud-apk.sh`**
   - 当指定 `--dll-only` 时，`build.sh` 完成 `[1/7]~[5/7]`（含 `OnGUI(` 与敏感词扫描、`patch_manifest.py --verify`、全部 CIL 门禁）后，将通过门禁的 `WemobaLanRuntime.dll`、`Assembly-CSharp.dll`、`AndroidManifest.xml`、`mainData` 输出至 `client-patch/out/staging/` 即结束，跳过本地 1.36 GB 的 `[6/7]~[7/7]` APK 写盘。
   - 紧接执行：
     ```bash
     SSH_KEY=/path/to/key bash tools/publish-cloud-apk.sh v7.x client-patch/out/staging
     ```
   - **预期端到端迭代耗时**：Mac 本地编译 + 门禁从 `~50-75 秒` 降至 **`~2-3 秒`**，上传 `256 KB` 耗时 **`~1 秒`**，腾讯云原地合包 + 双签名 + Gate 3 校验 **`~15 秒`**，全链路 **< 20 秒**即产出真机可下载直链。
