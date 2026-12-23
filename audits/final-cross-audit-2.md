# 终审交叉审计报告（Route 2）：服务端安全/并发、前后端协议终态与签名 APK 物理核验

- **审计时间**: 2026-12-22
- **工作目录**: `/Users/xianjuchuxiawushuiqi/全民超神`
- **审计模式**: 严格只读（未修改任何项目源码或构建产物）
- **总体结论**: **零 P0/P1 阻断 Bug（服务端安全防攻击、前后端核心建房/选人/帧同步协议与 APK 物理资源全部通过核验）**。仅存在 3 项不阻断联机的 P2 级优化/对齐建议及 1 项本地工具链说明（缺少 JDK/`apksigner`，无法在本地做密码学签名重验）。

---

## 一、前后端协议终态逐字段对齐核验

核验范围：
- 服务端：`wemoba-lan/server/src/protocol.ts`、`wemoba-lan/server/src/room_manager.ts`
- 客户端：`wemoba-lan/client-patch/runtime/LanProtocol.cs`、`wemoba-lan/client-patch/runtime/WemobaLanSession.cs`、`wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs`、`wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs`

| 消息 / 流程 | 关键字段核验 | 对齐状态 | 说明与定位 |
| --- | --- | --- | --- |
| `CREATE_ROOM_REQ` | `create_secret`、`mode`、`map_id` | 已对齐 | `WemobaLanSession.cs:338` 在本地存在口令时发送 `create_secret`；服务端返回 `INVALID_CREATE_SECRET` 后清空已存口令并弹出原生输入框 `WemobaLanNativeRoomUI.OpenCreateSecretDialog(hadSaved)`（`WemobaLanSession.cs:662`、`WemobaLanNativeRoomUI.cs:139`）。 |
| `JOIN_ROOM_REQ` | 无 `create_secret` | 已对齐 | 好友加房仅需 6 位数字房号（`WemobaLanNativeRoomUI.cs:294`），无需建房口令。 |
| `SWITCH_TEAM_REQ` | `targetTeam` / `targetSlot` | 已对齐 | `WemobaLanNativeRoomUI.cs:544-561` 支持点击空位换位或辅助按钮一键换边。 |
| `SELECT_HERO_REQ` | `hero_id`、`skin_id`、`ready`、`summoner_skill_2` | 已对齐（P0-1 已修复） | `LanProtocol.cs:505` 已解析 `pv.SummonerSkill2 = GetInt(p, "summoner_skill_2", 0);`，房主进出 3D 选人界面通过 `summoner_skill_2 == 1/0` 正确联动客机（`WemobaLanNativeRoomUI.cs:469-490`）。 |
| `START_MATCH_REQ` | `fill_ai`、`map_id` | 已对齐 | 房主可在房间界面切换 `FillAiBots` 并在选人确认后发起开局。 |
| `MATCH_INIT` / `BATTLE_LOADED` / `BATTLE_START` | 对局初始化、加载完成、开战 | 已对齐（含 P2 差异） | `FindRosterSlot` 已使用经 `hero_roster.ts` 核实的兜底英雄 ID `{22,23,28,29,30,33,34,35,36,37}`；`mainland_play_type` 差异见下方 **P2-1**。 |
| `RECONNECT_REQ` / `RECONNECT_RESP` | 断线重连与限频 | 已对齐（含 P2 建议） | 服务端已完成 IP 限频与鉴权失败计次；客户端保持 `CurrentMatchInit` 只读缓存至结算退出。 |
| `END_MATCH_REQ` | 结算上报与权限校验 | 已对齐 | `WemobaLanSession.cs` 的 `ReportEndMatch()` 保留只读 `CurrentMatchInit` 与 actor 映射至退出结算界面，`LEAVE_ROOM_RESP` 受 `!MatchEndReported` 保护。 |
| `FRAME_INPUT` / `FRAME_BROADCAST` / `REPLAY_RESP` | 帧同步与补帧防死循环 | 已对齐（P1-2/P1-6 已修复） | `LanProtocol.cs:356-472` 已实现异常安全 `ParseJson`、`GetInt`/`GetLong`/`GetUInt`/`GetBool`；`WemobaLanSession.cs` 已设置 `MAX_FRAME_BUFFER_AHEAD = 1800` 并加入严格补帧前进条件 `hasMore && list.Count > 0 && maxGot > prevExecuted && maxGot < latest`。 |

---

## 二、服务端安全、防攻击与高并发稳定性核验

核验范围：`wemoba-lan/server/src/{server,room_manager,config,protocol}.ts`、`docker-compose.yml`

1. **畸形 TCP 包与 Slowloris 半包防护**：
   - `FrameDecoder` 使用 `config.maxPacketBytes = 1024 * 1024`（1 MiB 硬上限，`config.ts:109`、`server.ts:192`），超长包/非法包触发 `ProtocolError` 后立即发送错误包并 `cleanup()`（`server.ts:226-231`）。
   - `stream.on('error')` 在 `attachTransportStream` 入口处即刻挂载（`server.ts:129`），防止 `ECONNRESET`/`EPIPE` 触发未捕获异常导致进程崩溃。
   - 空闲/半包连接由 `startHeartbeatSweep()` 定时调用 `roomManager.sweepDeadSessions()` 清理（`server.ts:78-80`、`room_manager.ts:372`）。
2. **建房口令与鉴权防爆破**：
   - `verifyCreateSecret` 使用 SHA-256 + `crypto.timingSafeEqual` 恒定时间比对（上一轮加固已落地并通过 `e2e_verify.ts`）。
   - `RECONNECT_REQ` 已接入 `isIpRateLimited` + `recordAuthFailure` 60 秒防爆破窗口。
   - `GET /rooms` 已脱敏，`END_MATCH_REQ` 已收紧为仅房主或活跃人类玩家可触发。
3. **单 IP 连接数上限与连接拒绝安全关闭**：
   - `ipConnCounts` 严格限制每 IP `maxConnsPerIp`（`server.ts:149-180`），超限拒绝时先 `stream.end(errPkt)` 并通过 `finish` 事件 + `80ms` `.unref()` 兜底销毁 socket，避免句柄泄漏与事件循环阻塞。
4. **帧历史内存上限与高并发稳定性**：
   - `MAX_FRAME_HISTORY_BYTES = 6 * 1024 * 1024`（6 MiB/房，`room_manager.ts:137, 1487`），超过后按 FIFO 淘汰并同步推进 `earliestBufferedFrame`，30 房并发上限可控（约 180 MiB）。
5. **容器与运行态加固**：
   - `docker-compose.yml` 已配置 `read_only: true` 与 `security_opt: ["no-new-privileges:true"]`。
   - 前序复测记录（`20261222-173019`）：`npm run typecheck && npm run build && npm run test:e2e && npm run test:e2e:dist` 全部 exit 0（`test:e2e` 9/9、`test:e2e:dist` 9/9，`rss=61.45MB`，60 帧锁步 `SHA-256=7cfea9fbac157d2f...`）。

---

## 三、终版签名 APK 物理二进制核验

核验对象：`wemoba-lan/client-patch/out/wemoba-lan-v1-signed.apk`（`648M`，对照原始包 `game-adventure-v54.apk` `555M`）

| 核验项 | 结果 | 实测详情 |
| --- | --- | --- |
| `AndroidManifest.xml` | 通过 | 大小 `21,728` 字节；含 `android.permission.INTERNET`、`android.permission.ACCESS_NETWORK_STATE`；`<uses-sdk>` 实测 `minSdkVersion=9`、`targetSdkVersion=24`。 |
| APK Signature Scheme v1 + v2 结构 | 结构通过（注工具限制） | v1 文件齐全：`META-INF/CERT.RSA`、`META-INF/CERT.SF`、`META-INF/MANIFEST.MF`；v2 Sig Block 位于 CD 偏移 `677,900,411`（`magic=b'APK Sig Block 42'`、`size=4,088`、`header_size_matches_footer=True`），块 ID 含 `0x7109871a`（v2 签名块，len=1398）及 `0x42726577`（len=2650）。 |
| 核心托管 DLL 存在性 | 通过 | `WemobaLanRuntime.dll`：`77,312` 字节；`Assembly-CSharp.dll`：`99,049,984` 字节。 |
| `WemobaLanRuntime.dll` `.NET` 元数据 | 通过 | `runtime=v2.0.50727`；`AssemblyRef` 共 5 项：`mscorlib (2.0.5.0)`、`Assembly-CSharp (0.0.0.0)`、`UnityEngine (0.0.0.0)`、`System (2.0.5.0)`、`Assembly-CSharp-firstpass (0.0.0.0)`——**零 `mscorlib 4.0` 引用**。 |
| `WemobaLanRuntime.dll` `MethodSpec` 表 | 核验记录（见 **P2-3**） | 共 5 条：`Messenger.Broadcast`（2 条，`Assembly-CSharp`）、`GameObject.GetComponentInChildren`（1 条，`UnityEngine`）、`GameObject.GetComponent`（1 条，`UnityEngine`）、`GameObject.AddComponent`（1 条，`UnityEngine`）。 |
| 明文建房口令 `chuxia0621` 扫描 | 通过 | 扫描 APK 内全部 `.dll/.xml/.json/.txt/.config/.properties`，命中数为 `0`。 |
| `assets/Res/HDScenes.unity3d` | 通过 | 大小 `54,153,897` 字节，与 V54 原包 SHA-256 100% 一致（`afc8dab5df4a6319...`）。 |
| DLL 内嵌 `.mresource` `HDScenes` | 通过 | `Assembly-CSharp.dll` 偏移 `3,629,160`，大小 `54,153,897` 字节，与 V54 原包 SHA-256 100% 一致（`afc8dab5df4a6319...`）。 |
| `sharedassets4.assets.split0/split1` | 通过 | `split0`（`1,048,576` B，`8a0ce93ff208ebaa...`）与 `split1`（`13,252` B，`5ad8eab1fe190d2d...`）均与 V54 原包 SHA-256 100% 一致。 |
| 10 张 `assets/Res/UI_BG_*.bytes` | 通过 | `10/10` 齐全，缺失 `0`（`jgns/ydn/szs/jlns/aywz/lfe/xsm/zltj/djzs/srzs`）。 |

**工具链环境说明**：本机未安装 `apksigner` / `aapt2`，`/usr/bin/jarsigner` 因缺少 Java Runtime 无法执行，因此本次未完成密码学签名的 `apksigner verify` 重验；上述 v1/v2 结论基于 APK 二进制签名块结构解析与 `META-INF` 清单校验。

---

## 四、问题清单（P0 / P1 / P2）

### P0（阻断）
无。

### P1（高优先级）
无。

### P2（非阻断建议 / 待后续迭代对齐）

1. **[P2-1] `mainland_play_type` 映射未从服务端字段读取**
   - **定位**: `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:622`、`wemoba-lan/client-patch/runtime/WemobaLanSession.cs`（`grep mainland_play_type` 为 0 命中）；服务端 `wemoba-lan/server/src/protocol.ts:69-71`。
   - **现状与根因**: 客户端将玩法枚举硬编码为 `1v1->5, 3v3->7, 5v5->11`，而服务端默认定义为 `1v1->5, 3v3->3, 5v5->9`。
   - **修复建议**: 在 `LanProtocol.ParseRoomSnapshot` 与 `ParseMatchInit` 中解析 `mainland_play_type`（并顺带保留 `stone_ids` / `player_num_id`），客户端优先使用服务端下发值，缺省再回退本地映射。

2. **[P2-2] `RECONNECT_RESP` 在 `CurrentMatchInit == null` 时未回填 `match_init`**
   - **定位**: `wemoba-lan/client-patch/runtime/WemobaLanSession.cs`。
   - **现状与根因**: 当前游戏内短时断线重连场景可复用内存中的 `CurrentMatchInit`，但若进程被杀后冷启重连，缺少从 `RECONNECT_RESP` 恢复 `match_init` 的兜底路径。
   - **修复建议**: 在 `RECONNECT_RESP` 处理分支中，当 `CurrentMatchInit == null` 且响应包含 `match_init` 时，调用 `LanProtocol.ParseMatchInit` 重建只读对局上下文。

3. **[P2-3] 真机复测确认 5 条跨程序集 `MethodSpec`（`Messenger.Broadcast` / `GameObject.*Component*`）**
   - **定位**: `wemoba-lan/client-patch/out/wemoba-lan-v1-signed.apk` 内 `assets/bin/Data/Managed/WemobaLanRuntime.dll`。
   - **现状说明**: `WemobaLanRuntime.dll` 仅含 5 条泛型 `MethodSpec` 调用，均为 Unity/项目常规 API（`Assembly-CSharp` 的 `Messenger.Broadcast` 2 条、`UnityEngine.GameObject` 的 `GetComponentInChildren`/`GetComponent`/`AddComponent` 3 条），无 `mscorlib 4.0` 或自定义跨模块泛型定义。建议真机冒烟时重点留意 `WemobaLanRuntime.dll` 首次触发这几处调用是否无 `MissingMethodException` / Mono AOT 报错。
