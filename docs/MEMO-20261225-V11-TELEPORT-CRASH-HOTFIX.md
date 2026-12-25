# v11 联机进局必现闪退（`TeleportNode::DoTeleport` IL 逆序）紧急修复备忘录（2026-12-25）

> **交接说明**：本会话已 100% 实证锁定 v11 线上联机全员同帧强制退出的根因，**本会话未修改任何客户端代码**，供合入/发版对话直接修复并重新打包。
>
> **线上服务端当前状态（已部署完成）**：
> - 云端 `ubuntu@42.194.211.103` 实际部署目录为 **`/home/ubuntu/wemoba-lan`**（注意：不是 `/opt/wemoba-lan-server`）。
> - 已同步最新 `wemoba-lan/server`（commit `dddbdc8`），容器 `wemoba-lan-server` 处于 `healthy`，`/healthz` 已生效：`min_client_build=11`、`max_rooms=60`、`create_secret_enabled=true`（热加载文件 `/home/ubuntu/wemoba-lan/config/create_room_secret.txt`，口令已脱敏）。

---

## 1. 事故现象与线上日志铁证

- **实测线上对局**：房间 `403230`（`5v5` 无限火力 `mapId=1913`，3 真人 + 7 AI，`randomSeed=2348069265`）。
  - 真人阵容：`slot 1` `#56 堕落天使 (10561)`、`slot 2` `#98 小丑傀儡师 (1098)`、`slot 7` `#84 圣殿骑士 (1084)`。
  - AI 阵容：`#72 雷神之锤`、`#86 核金弹头`、`#80 爆破萝莉`、`#81 电磁机皇`、`#71 暴力天女`、`#91 野性之力`、`#95 霜狼酋长`。
- **同帧全员同步强退**：
  - `frame=1..1050`（开局前 70 秒）：`frame_state_hash_ok` 连续 7 次全绿，零 desync。
  - **`frame=1105`（开局约 73 秒）**：3 台不同设备在 20ms~300ms 内全部 `ECONNRESET` 瞬间进程退出（强制退出）。
  - **重连 100% 复现**：2 名玩家重新输入房号重连后，收到完整回放帧 `1..2158+` 并开始追帧，**一追到同一逻辑帧（~1105 帧）立刻再次强制退出**。

---

## 2. 根因实证：`TeleportNode::DoTeleport()` IL 插入顺序颠倒

- **引入提交**：`541b5d8`（`ApplyStageBPackage2Hooks` -> `H2-4b: TeleportNode::DoTeleport`）。
- **缺陷位置**：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs:4965-4978`

```csharp
for (int i = 0; i < ins.Count; i++)
{
    MethodReference mr = ins[i].Operand as MethodReference;
    if (ins[i].OpCode == OpCodes.Callvirt && mr != null && mr.Name == "TurnToDir" &&
        mr.DeclaringType != null && mr.DeclaringType.FullName == "MAMI_Logic.LogicMovement")
    {
        Instruction ld0 = il.Create(OpCodes.Ldarg_0);
        Instruction callHook = il.Create(OpCodes.Call, resolveDirHook);
        il.InsertBefore(ins[i], ld0);      // BUG: 插入后 ins[i] 变成了 ld0，原 callvirt 顺移到 ins[i + 1]！
        il.InsertBefore(ins[i], callHook); // BUG: 把 callHook 插到了 ld0 前面！
        patched++;
        break;
    }
}
```

- **从 `wemoba-lan-v11-unified-signed.apk` 内 `Assembly-CSharp.dll` 实测反汇编的损坏 IL**：

```il
IL_004D: ldfld MAMI_Logic.ActorInfo Moba.BattleActor::actorInfo
IL_0052: ldfld MAMI_Logic.ActorBehavior MAMI_Logic.ActorInfo::behavior
IL_0057: ldfld MAMI_Logic.LogicMovement MAMI_Logic.ActorBehavior::logicMovement  ; 栈: [LogicMovement]
IL_005C: ldloc.1                                                                  ; 栈: [LogicMovement, LogicVector3]
IL_005D: call LogicVector3 LanHooks::ResolveTeleportTurnDir(LogicVector3, TeleportNode)  ; 错位弹出 (LogicMovement, LogicVector3)！
IL_0062: ldarg.0                                                                  ; 栈: [LogicVector3, TeleportNode]
IL_0063: callvirt void MAMI_Logic.LogicMovement::TurnToDir(LogicVector3)          ; 把结构体 LogicVector3 当 this 指针虚表解引用 -> 瞬间 SIGSEGV！
```

- **触发条件**：对局中**任意英雄或人机**第一次施放带 `setRot=true` 的 `TeleportNode` 瞬移/闪现技能（包含召唤师技能闪现及各瞬移技能）时，所有客户端同步执行 `DoTeleport()`，100% 触发原生 `SIGSEGV` 强制退出；且由于深度碰巧净值不变，原有静态门禁未能拦截。

---

## 3. 全量排查结论（已排除其他疑点）

已使用 Mono.Cecil 对 `wemoba-lan-v11-unified-signed.apk` 中的 `Assembly-CSharp.dll`、`WemobaLanRuntime.dll` 以及全部 151 个 iOS 回迁资源做全量扫描：

| 检查项 | 结果 | 说明 |
|---|---|---|
| 全量 399 个已注入方法 IL 栈深度平衡 | **0 错误** | 全部通过 |
| 全量 399 个已注入方法调用逆序扫描 | **仅 1 处** | **唯独 `TeleportNode::DoTeleport` (`WemobaPatcher.cs:4973-4974`)** |
| 全文 `InsertBefore(ins[...])` / `InsertAfter(ins[...])` | **仅 1 处** | 其余位置均为单条插入或引用局部变量 |
| 全量短跳转偏移（`ShortInlineBrTarget`）溢出检查 | **0 错误** | 全部在 `[-128, 127]` 范围内 |
| `WemobaLanRuntime.dll` 成员引用 & 泛型 `MethodSpec` | **0 错误** | 未解析类型/方法/字段 = 0，`MethodSpec` = 0 |
| iOS 151 无损贴图（含 `effect_high/low.bytes`、`bin/Data`） | **已排除** | 字节长度与校验全部自洽，非本次强退原因 |

> **附带发现（非本次闪退原因，可选观察）**：`MakeTypeAndMembersPublic` 提权基类方法导致 4 处 `public virtual` 被未提权子类 `protected override`（`BattleLeagueMobaRecordSystem::GainMoneyByKillHero`、`BattlePvpMobaRecordSystem::GainMoneyByKillHero`、`MoveAttack::SetFadeoutCrossTime`、`NormalAttack::SetFadeoutCrossTime`）。Unity 4.6 Mono 2.0 当前允许运行，如后续顺手整理 `MakeTypeAndMembersPublic` 可不对 `IsVirtual` 且非显式需要的方法强制改 `IsPublic`。

---

## 4. 最小修复方案

### 4.1 必改：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs:4970-4975`

先将目标指令缓存到局部变量 `turnCall`，再按正确顺序插入：

```csharp
Instruction turnCall = ins[i];
Instruction ld0 = il.Create(OpCodes.Ldarg_0);
Instruction callHook = il.Create(OpCodes.Call, resolveDirHook);
il.InsertBefore(turnCall, ld0);
il.InsertBefore(turnCall, callHook);
```

修复后的期望 IL（打包后必须反汇编确认）：

```il
IL_0057: ldfld MAMI_Logic.LogicMovement MAMI_Logic.ActorBehavior::logicMovement
IL_005C: ldloc.1
IL_005D: ldarg.0
IL_005E: call MAMI_Logic.LogicVector3 WemobaLan.LanHooks::ResolveTeleportTurnDir(MAMI_Logic.LogicVector3, Moba.Skill.TeleportNode)
IL_0063: callvirt System.Void MAMI_Logic.LogicMovement::TurnToDir(MAMI_Logic.LogicVector3)
```

### 4.2 建议顺手加固：在 `WemobaPatcher.cs` 中加断言

就在 `H2-4b` 插完后（或 Patcher 末尾）加一个极简检查：确认 `TeleportNode::DoTeleport` 中 `ResolveTeleportTurnDir` 的前一条是 `OpCodes.Ldarg_0`、后一条是 `callvirt LogicMovement::TurnToDir`，防止回归。

---

## 5. 发版与协议策略提醒

1. **必须重装完整 APK，无法通过热更 DLL 修复**：损坏的 IL 位于宿主 `assets/bin/Data/Managed/Assembly-CSharp.dll`，热更新仅替换 `WemobaLanRuntime.dll`，无法修复该崩溃。
2. **是否升级协议号（`v11` -> `v12`）决策建议**：
   - **如果沿用 `v11`**：服务端无需任何改动，但已安装第一版坏 v11 包的玩家如果没重装，进局只要有人放闪现/瞬移还是会自己闪退（不影响已装修复包的玩家，但会造成坑队友）。
   - **建议直接升 `CLIENT_BUILD_VERSION = 12`（可选）**：同步把云端 `/home/ubuntu/wemoba-lan/docker-compose.yml` 的 `MIN_CLIENT_BUILD` 升至 `12` 并 `sudo docker compose up -d --build`，即可在进房阶段强制拦截所有已发出去的坏 v11 包，避免新旧包混排闪退（热加载口令文件 `/home/ubuntu/wemoba-lan/config/create_room_secret.txt` 保持不变）。
3. **重打包命令与验证要点**：
   - 执行 `wemoba-lan/client-patch/build.sh` 重新生成修复包（CAS 缓存会自动命中未变更层，只需重跑 Patcher + 签名）。
   - 发包前用 Mono.Cecil / `monodis` 实测确认新 APK 内 `TeleportNode::DoTeleport()` 的 IL 顺序为 `ldloc.1 -> ldarg.0 -> call ResolveTeleportTurnDir -> callvirt TurnToDir`。
