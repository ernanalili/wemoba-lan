# 《全民超神》(WeMOBA) 逆向工作台与构建发布速查 (`RE-WORKBENCH.md`)

本文档面向所有新开工作窗口（Codex / Gemini / Antigravity），提供本地静态逆向三件套（全量反编译 C# 源码库、毫秒级 IL XRef SQLite 索引、非代码资产 JSON 导出库）与现行本地构建 / 线上热更标准命令流。

> **发布渠道边界**：已永久停用腾讯云整包 APK HTTP 直链下载。整包 APK 一律本地构建过门禁后交网盘/群文件分发；腾讯云仅部署联机/账号服务端与 `<1 MB` 热更通道（`tools/publish-hotfix.sh`）。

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
1. **零私钥泄露**：严禁读取、打印、提交或向云端上传任何 `*.pem`、`*.key`、`.env*`、`*.jks`、`*.keystore` 文件。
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

## 5. 现行构建与线上发布标准命令

```bash
cd /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan

# 1) 日常改 runtime/*.cs 静态自检（Mono 2.0 5 道门禁 + ABI 校验，复用 .wemoba-build-cas）
bash client-patch/build.sh --dll-only

# 2) 确定性污点扫描（0 新增 P0 污染）
python3 -B tools/audit_desync_taint.py

# 3) 需要发新底包时在本地完整打双签名 APK（产出后直接通过网盘/群文件分发）
DEV_HOTFIX=1 HOTFIX_VERSION=v22 bash client-patch/build.sh

# 4) 纯热更发布到腾讯云热更通道（仅上传 <1 MB WemobaLanRuntime.dll 与 hotfix-meta.json）
#    需保证 client-patch/out/v20/hotfix-abi-symbols.txt 零变动
#    bash tools/publish-hotfix.sh ...
```
