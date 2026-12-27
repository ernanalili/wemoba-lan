# WeMOBA (`wemoba-lan`) Agent Engineering Contract (`AGENTS.md`)

> 适用于本仓库所有 Codex / AI 编码代理会话。严格优先于通用默认习惯。

## 1. 严禁防御性测试与防御性代码膨胀（硬红线）
- **默认零测试文件**：除非当次任务明确要求，**严禁创建、修改或提交任何 `*Test*.cs`、`*.test.*`、Mock 桩或合成测试脚手架**。如需临时算术自检，不得在仓库内遗留任何文件。
- **严禁静默防御兜底（Fail-Fast 原则）**：
  - 严禁在核心业务、帧同步、AI、技能或锁步逻辑中随意添加无契约依据的 `try/catch (Exception)` 静默吞错、返回猜测性默认值、冗余 `null` 防御链或推测性降级分支。
  - 在 15Hz 确定性锁步 MOBA 中，静默兜底会掩盖真实 Bug 并导致隐蔽帧同步分叉（Desync）。内部逻辑契约错误必须显式暴露；仅在真正的外部边界（磁盘文件、网络字节流、Unity 4.6 裁剪 API / 硬件 Shader 探测）做精确错误处理。
- **最小化 Diff**：每行改动必须直接服务当前目标；禁止顺手重构无关代码、格式化相邻代码块或引入单次调用的抽象包装。

## 2. 权威验收门禁（替代乱写单元测试）
客户端（`client-patch/`）修改必须仅通过仓库既有静态门禁验收：
1. `bash client-patch/build.sh --dll-only`（Mono `-nostdlib -sdk:2 -warnaserror`、CIL 0 BROKEN、0 泛型 MethodSpec、0 `.NET 4.x`/`System.Core` 引用、SmartAI 0 浮点指令、ABI 符号全量一致）
2. `python3 tools/audit_desync_taint.py`（0 新增确定性污染）
3. `v20` 路线 B 联机/回放路径 0 处 Unity NavMesh 泄漏

## 3. 运行时与 Unity 4.6.7p3 / Mono 2.0 铁律
- 新运行时模块使用纯 `static class`，不新增 `MonoBehaviour` 子类，禁用 `System.Linq`、闭包 lambda、泛型 MethodSpec、战斗逻辑帧内 `Time.time` / 浮点三角函数 / 非确定性随机源。
- 严禁修改顶层只读底包 APK / `.unity3d`；严禁读取、打印或提交任何 `*.pem` / `*.key` / `.env*` / `*.keystore`；严禁在 `client-patch/runtime/` 中使用 `OnGUI(`。
- 已有逆向工具优先复用：`tools/query_xref.py`（`ref-xref.sqlite`）、`tools/data_compiler.py`、`ref-assets-dump/`，避免盲目全目录 `grep` 166 MB 反编译目录。
