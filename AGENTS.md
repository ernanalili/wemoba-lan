# WeMOBA 32 位端与联机服务端工程契约 (`wemoba-lan/AGENTS.md`)

> 适用于本仓库所有 Antigravity / Codex / Gemini 会话。当前主开发分支：`feat/v20-route-b`（当前底包开发基线 `v23`，Wave 2 统一升级热更版本）。

---

## 1. 严禁防御性测试与静默兜底（硬红线）

- **默认零测试文件**：除非当次请求明确要求，**严禁创建、修改或提交任何 `*Test*.cs`、`*.test.*`、Mock 桩或合成测试脚手架**。
- **Fail-Fast（拒绝静默吞错）**：
  - 严禁在帧同步、AI、技能、选人、房间状态机或锁步逻辑中随意添加无契约依据的 `try/catch (Exception)` 静默吞错、猜测性默认值或降级分支。
  - 在 15 Hz 确定性锁步 MOBA 中，静默兜底会掩盖真实缺陷并导致隐蔽分叉（Desync）；仅在真正的外部 I/O 边界（磁盘文件、网络字节流、Unity 4.6 裁剪 API / 硬件 Shader 探测）做精确错误处理。
- **最小化 Diff**：每行改动必须直接对应当前目标，不顺手格式化相邻代码或重构无关逻辑。

---

## 2. 权威验收门禁（所有客户端改动必过）

1. **客户端 5 道静态门禁**：
   ```bash
   bash client-patch/build.sh --dll-only
   ```
   要求：Mono `-nostdlib -sdk:2 -warnaserror` 0 warning、CIL 0 BROKEN、0 泛型 `MethodSpec`、0 `.NET 4.x`/`System.Core`/LINQ、SmartAI 0 浮点指令、被提升可见性的非 `[SerializeField]` 字段全部带 `IsNotSerialized`。
2. **ABI 边界锁检查**：
   - 纯热更迭代（`v21-hf*`）必须保证 [`client-patch/out/v20/hotfix-abi-symbols.txt`](file:///Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan/client-patch/out/v20/hotfix-abi-symbols.txt) 行数与 SHA-256 **零变动**；
   - 凡需新增 `WemobaPatcher.cs` IL 挂点的改动（如摇骰子按钮拦截、无限乱斗互斥解耦、登录账号 UI 拦截），必须集中规划进下一次底包（`v22`），且每个 Cecil 挂点须校验声明类型、签名与精确单点命中。
3. **确定性污点与导航门禁**：
   - `python3 -B tools/audit_desync_taint.py`：0 新增 P0 确定性污染；
   - Route B 联机/回放路径 0 处 Unity `NavMeshAgent` 泄漏。
4. **服务端 (`server/`) 校验**：
   - TypeScript 类型/语法检查无报错，协议修改同步更新 `server/src/protocol.ts` 与客户端 `client-patch/runtime/LanProtocol.cs`。

---

## 3. Unity 4.6.7p3 / Mono 2.0 与逆向工具铁律

- 新运行时模块使用纯 `static class`，**禁止新增 `MonoBehaviour` 子类**，禁止 `System.Linq`、闭包 lambda、泛型 `MethodSpec`、`OnGUI(`，禁止在 15 Hz 战斗逻辑帧内使用 `Time.time` / 浮点三角函数 / 非确定性随机源 / 无序容器遍历参与权威裁决。
- 逆向优先使用本地三件套：`python3 tools/query_xref.py`（`ref-xref.sqlite`，5~15 ms）、`python3 tools/data_compiler.py`（TDR/SkillFlow/BevTree/Spawner 双向编译）、`ref-assets-dump/` JSON；**严禁盲目全目录 `grep` 166 MB `ref-decompiled-cs/`**。
- 严禁修改根目录只读底包 APK / `.unity3d`；严禁读取/打印/提交任何 `*.pem`、`*.key`、`.env*`、`*.keystore`。

---

## 4. 排位模式隔离铁律（默认按官方原版执行）

- **排位对局零自定义改动**：`WemobaLanSession.IsOfficialRankedMatch()` 为 `true` 的排位赛对局，英雄数值与机制、召唤师技能（如净化、闪现）、装备价格/属性/效果、Buff、兵线与野怪曲线、对局规则**一律按官方原版执行**，不得套用任何自定义平衡性调整或非官方行为改动。
- **新增改动必须显式豁免排位**：后续在运行时 Hook 或数据覆盖层新增任何战斗/数值/机制改动时，必须先判断 `WemobaLanSession.IsOfficialRankedMatch()`（或走官方表快照隔离），确保排位入口不受影响。
