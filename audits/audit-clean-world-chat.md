# 大厅世界聊天彻底清理人机对话、仅保留用户公告 — 三轮深度反汇编审计与隔离原型验证报告

- **审计目标**：100% 查清并根除大厅「世界聊天/综合频道」中不断刷出的人机假玩家对话（含大厅左下角小窗预览条 `FChatMiniPanel` 与点开世界/综合聊天大面板 `FChatPanel` 后的历史列表），100% 保留用户开源免费防倒卖系统公告（冷启动、页签切换、进出单机/联机返城与定时巡检均稳定置顶可见），100% 不影响联机房间聊天（`ROOM_CHAT_BROADCAST`）与局内快捷/文字聊天。
- **底盘与源码基线**：`game-adventure-v55-merged-a16.apk` + `wemoba-lan/client-patch/` 当前主干（严格只读调研，工作区正式源码与构建脚本零改动）。

---

## 第 1 轮：全量反汇编溯源（人机世界聊天来源、频道枚举与完整触发链）

### 1.1 全程序 5,280 个类交叉扫描结论：唯一人机假聊天发生器为 `GodxWorldChatLocal`
对 `game-adventure-v55-merged-a16.apk` 内 `assets/bin/Data/Managed/Assembly-CSharp.dll` 执行全量 `monodis` 反汇编（共 `5,280` 个类定义），逐一扫描所有聊天、滚动公告、广播及尾部离线改装类（索引 `[5262]..[5279]` 共 18 个静态类）：
- **唯一世界频道人机对话发生器**：`[5264] public static class GodxWorldChatLocal`（RVA `0x36dc74..0x37f9c0`）。
- **其余 17 个离线改装类交叉排除**：`LoadingArtwork`、`GodxLocalProfile`、`GodxRankedLocal`、`GodxBotRoster`、`GodxModesLocal`、`GodxLeaderboards`、`GodxVisuals`、`GodxLocalSkin`、`AdventureStones34`、`ArenaPortraits43`、`Growth35`、`InitialStones37`、`LocalArena18`、`LocalPreferences41`、`VersusStoneLevels40`、`VersusStones39`、`WidescreenSafe55` 均**零引用** `FChatMgr` / `FChatInfo` / `EChatChn`。
- **局内聊天完全独立**：局内快捷信号与局内打字走独立的 `BattleChatChannel` / `BattleChatPanel` / `BattleChatView` / `FastChat*` 体系，不读写大厅 `FChatMgr.dicChatRecord`。

### 1.2 `EChatChn` 频道枚举与 `FChatMgr` 路由矩阵
反汇编 `EChatChn`（类索引 `[2084]`）、`FChatMgr::addChatInfo`（RVA `0x1388ac`）、`FChatMgr::addSystemChatInfo`（RVA `0x1388fc` / `0x139048`）及 `FChatMgr::getChnName`（RVA `0x138bc8`）：

| `EChatChn` 枚举 | 数值 | UI 前缀标签 | `FChatMgr::addChatInfo(info, unread)` 写入桶 | `FChatMgr::addSystemChatInfo(string)` 原生写入桶 |
| :--- | :---: | :--- | :--- | :--- |
| `EChatChn.All` | `0` | 综合（大厅左下角 `FChatMiniPanel` 预览源 & `FChatPanel` 默认页签） | 所有**非 `Team(2)`** 消息均会额外同步写入 `dicChatRecord[All(0)]`（`IL_0015..IL_002c`） | 若 `curShowChn == All(0)` 仅写入 `All(0)`；若 `curShowChn != All(0)` 写入 `curShowChn` + `All(0)` |
| `EChatChn.World` | `1` | `[FFFFFF]【世界】[-]` | `dicChatRecord[World(1)]` + `dicChatRecord[All(0)]` | **默认漏写**（冷启动 `curShowChn == All(0)` 时根本不会写入 `World(1)`！） |
| `EChatChn.Team` | `2` | `[A0F000]【队伍】[-]`（联机房间聊天 `OnRoomChatBroadcast` 使用） | **仅** `dicChatRecord[Team(2)]`（`IL_001b: beq IL_0031` 显式跳过 `All(0)`，退队时由 `onQuitTeam` 清空） | 若玩家进过房间使 `curShowChn == Team(2)`，原生调用反而会误写入 `Team(2)`！ |
| `EChatChn.Private` | `3` | `[CA00FF]【私聊】[-]` | `dicChatRecord[Private(3)]` + `dicChatRecord[All(0)]` | 不写入 |
| `EChatChn.System` | `4` | `[ff0000]【系统】[-]` | `dicChatRecord[System(4)]` + `dicChatRecord[All(0)]` | 仅当 `curShowChn == System(4)` 时才写入 `System(4)` |
| `EChatChn.League` | `5` | `[A0F000]【战队】[-]` | `dicChatRecord[League(5)]` + `dicChatRecord[All(0)]` | 不写入 |
| `BattleAll` / `BattleAlly` | `6` / `7` | 局内全体 / 局内友方 | 归属局内 `BattleChatChannel` 独立容器 | 不写入 |

### 1.3 人机对话与旧版系统欢迎词的全部注入点
1. **`GodxWorldChatLocal` 语料与全程序仅有的 5 处引用点**：
   - **假人语料（`GodxWorldChatLocal::.cctor`）**：静态初始化 `96` 个假玩家昵称（`"老张"`、`"阿飞"`、`"小陈"`、`"阿杰"`、`"木头"`、`"白菜"`、`"手残党"`、`"塔下罚站"` 等）与 `96` 幕双人剧本共 `244` 条假台词（`"有人吗"` / `"缺个前排"` / `"来了"`、`"还有人打不"` / `"这把别送就行"` 等）；`BuildPeople()` 随机洗牌抽取 24 人构造 `FChatPlayer`（伪造 UID 区间 `700,000,000 .. 709,999,923`，25% 概率伪造 `VIP 1~4` 橙名）。
   - **调用点 1 — `FChatMiniPanel::Update()`（RVA `0x134c5d`）**：大厅左下角聊天条每帧执行 `GodxWorldChatLocal.Tick(this.chatMgr)`。
   - **调用点 2 — `FChatPanel::Update()`（RVA `0x1355df`）**：点开全屏聊天面板时每帧执行 `GodxWorldChatLocal.Tick(this.chatMgr)`。
   - **调用点 3 & 4 — `FChatMgr::OnLogin()`（RVA `0x137fc3`）与 `FChatMgr::OnLogout()`（RVA `0x137feb`）**：调用 `GodxWorldChatLocal.Reset(this)` 重置 `seeded = false`、`nextAt = now + 1f`。
   - **调用点 5 — `FChatMgr::SendChatReq(EChatChn, string, ulong, string)`（RVA `0x13894c` `IL_0000..IL_000d`）**：调用 `GodxWorldChatLocal.TryWorldSend(this, chn, content)`，仅用于玩家本人在离线 `World(1)` 手动点发送时做本地自回显（避免向离线死连接发包），不产生任何假人消息，但末尾带有一句 `Debug.Log("GODX_LOCAL_CHAT own message ...")`。
2. **`Tick` + `Emit` 刷屏时间轴与用户公告被淹没根因**：
   - 只要 `TransAction.currentSceneType == SceneType.Main (1)` 且 `RoleInfoCache.playerBase != null`，进主城 `1.0s` 时首次触发 `!seeded`：一次性连发 `6 + 1 = 7` 条 `EChatChn.World(1)` 假消息（同时写入 `World(1)` 与 `All(0)`），此后每隔 `Random.Range(2.0f, 3.8f)` 秒无限追加假消息并刷 `Debug.Log("GODX_LOCAL_CHAT ...")`。
   - 当前 `LanHooks::TickPendingColdStartNotice()` 在进主城 `1.2s` 才调用一次 `mgr.addSystemChatInfo(...)`：不仅晚于 `1.0s` 首波 7 条假对话、十余秒后即在左下角小窗被彻底顶走，而且因原生 `addSystemChatInfo` 未写入 `dicChatRecord[EChatChn.World(1)]`，玩家点开聊天框切到【世界】页签时甚至完全看不到用户公告！
3. **旧版 2015 官方系统欢迎词残留入口**：
   - `FChatMgr::LoginInit(bool)`（监听 `"UIEvent_Login_loginMsg"`）调用 `FChatMgr::ShowSystemWelcom()`（RVA `0x139035`），向聊天框推送 `Tdr.bytes` 中 `TipsPromptBoxDesc(1504)`：`"欢迎您来到全民超神，召唤师联盟温馨提示您，小心不法分子的广告骗局，谨防上当受骗哦！"`。将其一并重定向为用户开源免费公告后，大厅聊天即可做到 100% 纯净、仅剩用户自己的公告。

---

## 第 2 轮：三层外科手术式方案设计与 `/tmp/gemini_clean_world_chat_proto` 隔离原型验证

### 2.1 三层零误伤架构设计
1. **第 1 层（纯 IL 断根，零假人分配、零每帧开销、零日志刷屏）**：
   - 将 `GodxWorldChatLocal` 的 `Tick(1)`、`Reset(1)`、`Emit(2)`、`BuildPeople(0)`、`BeginScene(0)` 方法体全部清空重写为单指令 `ret`；将 `TryWorldSend(3)` 中的 `UnityEngine.Debug::Log(object)` 替换为 `pop`。
   - 将专为驱动 `Tick` 而生的 `FChatMiniPanel::Update(0)` 与 `FChatPanel::Update(0)` 重写为单指令 `ret`，常规大厅运行期间甚至不会触发 `GodxWorldChatLocal::.cctor`（省去 96 假名 + 244 台词静态字符串数组常驻内存）。
2. **第 2 层（`FChatMgr` 入口兜底拦截 + 旧欢迎词重定向）**：
   - 在 `FChatMgr::addChatInfo(FChatInfo, bool)` 入口前置 `PrependBoolInterceptVoid` -> `LanHooks::ShouldBlockLobbyWorldBotChat(FChatMgr, FChatInfo)`：
     - **严格放行** `EChatChn.Team (2)`（联机房间 `OnRoomChatBroadcast`）、`Private (3)`、`System (4)`、`League (5)`、`BattleAll (6)`、`BattleAlly (7)`（直接 `return false`）。
     - 对 `EChatChn.World (1)` / `EChatChn.All (0)`，精准拦截所有假人 UID（`700000000..710000000`）及一切非本地真实玩家的伪造 `FChatInfo`。
   - 将 `FChatMgr::ShowSystemWelcom()` 重写为 `ldarg.0; call LanHooks::EnsureCleanLobbyWorldChatNotice(FChatMgr); ret`，彻底取代旧版 `1504` 官方欢迎词。
3. **第 3 层（`All(0)` + `World(1)` + `System(4)` 三桶幂等置顶常驻与零 GC 巡检）**：
   - 构造唯一缓存实例 `_cachedCanonicalOpenSourceChatInfo`（`chn = EChatChn.System`，`sender = new FChatPlayer(ulong.MaxValue, "系统消息")`——直接传字面量 `"系统消息"` 避免 `Tdr.bytes` 未加载完成时 `GetTipsPromptBoxString(1505)` 返回 `"1505"` 的冷启动竞态，`text = "[ffcc33]" + ShortOpenSourceNoticeText + "[-]"`，`time = GetCurrentUnixSecondsUtc()` 正确对应 `ServerTime.SecToDateTime` 显示当前真实时间）。
   - 在 `FChatMgr::Init`、`FChatMgr::OnLogin`（紧跟 `dicChatRecord.Clear()` 之后）、`FChatMiniPanel::OnEnable`、`FChatPanel::OnShow`、`MainEntryCtrl::OnShow`（每次进主城立即生效，无需等 `1.2s`）以及 `TickPendingColdStartNotice`（每 `5.0s` 一次非战斗态零 GC 幂等巡检）统一调用 `EnsureCleanLobbyWorldChatNotice`：
     - 自动剔除 `All(0)`、`World(1)`、`System(4)` 中任何残留假人消息、旧 `1504` 欢迎词与重复公告，确保用户公告始终位于索引 `0`（唯一置顶）；
     - **仅当列表发生实际变更（`changed == true`）时**才重置 `overCnt = 0 / unreadCnt = 0 / countWhenBind = chats.Count` 并广播 `"UI_CHAT_RECEIV_NEW_CHAT"`（稳态巡检 `0` 堆内存分配、`0` 多余 UI 刷新）。

### 2.2 IL Hook 点精确清单

| 目标类 | 目标方法 | 参数个数 | IL 改写方式 | 作用 |
| :--- | :--- | :---: | :--- | :--- |
| `GodxWorldChatLocal` | `Tick` / `Reset` / `Emit` / `BuildPeople` / `BeginScene` | `1` / `1` / `2` / `0` / `0` | 清空方法体 -> `ret` | 纯 IL 彻底废除世界人机假聊天发生器 |
| `GodxWorldChatLocal` | `TryWorldSend` | `3` | `Debug::Log(object)` -> `pop` | 保留离线手动打字防死连接保护，剥离 `GODX_LOCAL_CHAT` 日志 |
| `FChatMiniPanel` / `FChatPanel` | `Update` | `0` | 清空方法体 -> `ret` | 移除每帧 `GodxWorldChatLocal::Tick` 轮询调用 |
| `FChatMgr` | `ShowSystemWelcom` | `0` | 重写为 `ldarg.0; call EnsureCleanLobbyWorldChatNotice; ret` | 用开源免费公告取代 2015 旧系统欢迎语 (`ID 1504`) |
| `FChatMgr` | `addChatInfo` | `2` | `PrependBoolInterceptVoid` -> `ShouldBlockLobbyWorldBotChat(2)` | 兜底阻断 `World/All` 假人消息，`100%` 放行 `Team` 联机房聊 |
| `FChatMgr` | `Init` / `OnLogin` | `0` / `0` | `InsertBeforeEveryRet` -> `EnsureCleanLobbyWorldChatNotice(1)` | 启动首帧 & `OnLogin` 清表后立即幂等写入用户公告 |
| `FChatMiniPanel` | `OnEnable` | `0` | `PrependVoidCall` -> `OnChatMiniPanelEnable(1)` | 左下角小窗 `setAnchor` 绑定前确保公告就绪 |
| `FChatPanel` | `OnShow` | `1` | `PrependVoidCall` -> `OnChatPanelShowPre(1)` | 点开聊天大面板（综合/世界/系统页签）前确保公告就绪 |

---

## 第 3 轮：全场景状态流转边界复核与可直接落地工程蓝图

### 3.1 四大边界场景逐项复核结论
1. **场景 A — 冷启动刚进主城（`0.0s ~ 1.2s ~ 常驻`）**：
   - `GameContext::Init` -> `FChatMgr::Init` 首帧即将公告同步写入 `All(0)`、`World(1)`、`System(4)`；`FChatMiniPanel::OnEnable` 与 `MainEntryCtrl::OnShow` 再次幂等确认，因此主城刚露面的**第 0 帧**左下角小窗即显示 `【系统】系统消息：【开源免费声明】...`（消除了原先 `0.0s ~ 1.2s` 空白与 `1.0s` 被 7 条假人刷屏覆盖的问题）；`1.2s` 弹窗时刻 `EnsureCleanLobbyWorldChatNotice` 检测到公告已在索引 `0`，**不会重复插入第二条**。
2. **场景 B — 打完单机（闯关 / 竞技场 / 排位 / 1v1 / 3v3 / 5v5 人机）结算回到大厅**：
   - 战斗场景卸载返回 `SceneType.Main (1)` 时重新激活 `MainEntryCtrl::OnShow` 与 `FChatMiniPanel::OnEnable`：`GodxWorldChatLocal::Tick` 与 `FChatMiniPanel::Update` 已为单指令 `ret`，绝不会触发原版“距上次 Tick 超过 8 秒后 0.4 秒重新刷假人”的逻辑；`dicChatRecord` 内的唯一用户公告保持置顶可见。
3. **场景 C — 进入联机房间聊天（`ROOM_CHAT_BROADCAST`）再退出房间回到大厅**：
   - **房间内**：`LanHooks::OnRoomChatBroadcast` 构造 `info.chn = EChatChn.Team (2)` 调用 `mgr.addChatInfo(info, false)` -> `ShouldBlockLobbyWorldBotChat` 见 `chn != World && chn != All` 立即返回 `false` 放行 -> 写入 `dicChatRecord[Team(2)]` 并在 `PVPTeamPanelCtrl` 的 `FChatTeamPanel` 正常实时收发。
   - **退房返城隐藏坑修复（第 3 轮新发现）**：反汇编 `FChatTeamPanel::Start()`（RVA `0x1361ce`）发现进入房间面板会把 `FChatMgr.curShowChn` 改成 `EChatChn.Team (2)`，而 `FChatMgr::onQuitTeam()`（RVA `0x137e9c`）仅清空 `dicChatRecord[Team(2)]` 却未把 `curShowChn` 复位回 `EChatChn.All (0)`！本方案在 `EnsureCleanLobbyWorldChatNotice` 中增加 `!IsOnlineRoom && !IsOnlineGame && !mgr.isOpenChatPanel && mgr.curShowChn == EChatChn.Team` 时自动复位 `mgr.curShowChn = EChatChn.All`，彻底杜绝退房后 `curShowChn` 悬留在 `Team(2)` 的状态污染。
4. **场景 D — 局内快捷信号与局内文字聊天（`BattleChat*` / `FastChat*`）**：
   - 局内 `BattleChatChannel` 独立维护 `EChatChn.BattleAll (6)` / `BattleAlly (7)`，且非战斗巡检严格受 `BattleUitls.CurrentBattle == null` 门控，局内帧耗时与聊天逻辑 100% 零干扰。

### 3.2 可直接落地的 `WemobaPatcher.cs` 补丁代码

#### (1) `PromoteVisibility` 的 `fullTypePromotions` 数组新增 3 个类型
```csharp
                "FChatMgr",
                "FChatRecord",
                "FChatMiniPanel",
                "FChatPanel",
```

#### (2) `RunApply` 中（紧跟 `ApplyFeatureJCleanLoadingArtwork(mod, managedDir, hooksType);` 之后）新增调用
```csharp
                // 14. Clean Lobby World Chat (100% Purge GodxWorldChatLocal Fake Bots, Keep Only User Open-Source Notice)
                ApplyFeatureKCleanLobbyWorldChat(mod, hooksType);
```

#### (3) `WemobaPatcher.Program` 类末尾新增 `ClearVoidMethodToRet` 与 `ApplyFeatureKCleanLobbyWorldChat`
```csharp
        // ---------------- Feature K: Clean Lobby World Chat (Eliminate All Bot Dialogues, Keep User Notice Only) ----------------

        private static void ClearVoidMethodToRet(MethodDefinition md)
        {
            md.Body.Variables.Clear();
            md.Body.ExceptionHandlers.Clear();
            md.Body.InitLocals = false;
            md.Body.Instructions.Clear();
            md.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
        }

        private static void ApplyFeatureKCleanLobbyWorldChat(ModuleDefinition mod, TypeDefinition hooksType)
        {
            // 1. Pure-IL root elimination of GodxWorldChatLocal fake bot generator & logcat spam
            TypeDefinition botChatType = RequireType(mod, "GodxWorldChatLocal");
            ClearVoidMethodToRet(RequireMethod(botChatType, "Tick", 1));
            ClearVoidMethodToRet(RequireMethod(botChatType, "Reset", 1));
            ClearVoidMethodToRet(RequireMethod(botChatType, "Emit", 2));
            ClearVoidMethodToRet(RequireMethod(botChatType, "BuildPeople", 0));
            ClearVoidMethodToRet(RequireMethod(botChatType, "BeginScene", 0));

            MethodDefinition tryWorldSendMd = RequireMethod(botChatType, "TryWorldSend", 3);
            ExpandShortBranches(tryWorldSendMd.Body);
            int strippedTrySendLogs = 0;
            foreach (Instruction ins in tryWorldSendMd.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                {
                    MethodReference mr = ins.Operand as MethodReference;
                    if (mr != null &&
                        mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.Debug" &&
                        mr.Name == "Log" &&
                        mr.Parameters.Count == 1 &&
                        mr.ReturnType.FullName == "System.Void")
                    {
                        ins.OpCode = OpCodes.Pop;
                        ins.Operand = null;
                        strippedTrySendLogs++;
                    }
                }
            }
            if (strippedTrySendLogs != 1)
            {
                throw new InvalidOperationException("Expected 1 Debug::Log site in GodxWorldChatLocal::TryWorldSend, stripped " + strippedTrySendLogs);
            }

            // 2. Eliminate per-frame GodxWorldChatLocal::Tick polling in FChatMiniPanel::Update & FChatPanel::Update
            TypeDefinition miniPanelType = RequireType(mod, "FChatMiniPanel");
            TypeDefinition chatPanelType = RequireType(mod, "FChatPanel");
            ClearVoidMethodToRet(RequireMethod(miniPanelType, "Update", 0));
            ClearVoidMethodToRet(RequireMethod(chatPanelType, "Update", 0));

            // 3. Defense-in-depth runtime filter & persistent user notice seeding across All(0) + World(1) + System(4)
            TypeDefinition chatMgrType = RequireType(mod, "FChatMgr");
            MethodReference ensureNoticeRef = ImportHook(mod, hooksType, "EnsureCleanLobbyWorldChatNotice", 1);

            MethodDefinition welcomeMd = RequireMethod(chatMgrType, "ShowSystemWelcom", 0);
            welcomeMd.Body.Variables.Clear();
            welcomeMd.Body.ExceptionHandlers.Clear();
            welcomeMd.Body.InitLocals = false;
            welcomeMd.Body.Instructions.Clear();
            {
                ILProcessor wil = welcomeMd.Body.GetILProcessor();
                wil.Append(wil.Create(OpCodes.Ldarg_0));
                wil.Append(wil.Create(OpCodes.Call, ensureNoticeRef));
                wil.Append(wil.Create(OpCodes.Ret));
            }

            PrependBoolInterceptVoid(
                RequireMethod(chatMgrType, "addChatInfo", 2),
                ImportHook(mod, hooksType, "ShouldBlockLobbyWorldBotChat", 2),
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1)
            );

            InsertBeforeEveryRet(
                RequireMethod(chatMgrType, "Init", 0),
                ensureNoticeRef,
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            InsertBeforeEveryRet(
                RequireMethod(chatMgrType, "OnLogin", 0),
                ensureNoticeRef,
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );

            PrependVoidCall(
                RequireMethod(miniPanelType, "OnEnable", 0),
                ImportHook(mod, hooksType, "OnChatMiniPanelEnable", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );
            PrependVoidCall(
                RequireMethod(chatPanelType, "OnShow", 1),
                ImportHook(mod, hooksType, "OnChatPanelShowPre", 1),
                Instruction.Create(OpCodes.Ldarg_0)
            );

            Console.WriteLine("[WemobaPatcher] Applied Clean Lobby World Chat (GodxWorldChatLocal Tick/Reset/Emit/BuildPeople/BeginScene -> ret, FChatMiniPanel/FChatPanel Update -> ret, All+World+System notice persistence).");
        }
```

### 3.3 可直接落地的 `LanHooks.cs` 运行时代码（替换原 `ShowColdStartOpenSourceNotice` 与 `TickPendingColdStartNotice` 段）
```csharp
        private const string OpenSourceNoticeKeyword = "开源免费声明";
        private const string LegacyOfficialWelcomeKeyword = "召唤师联盟温馨提示";
        private const string ColoredLobbyChatNoticeText = "[ffcc33]" + ShortOpenSourceNoticeText + "[-]";
        private const ulong FakeWorldBotUidMin = 700000000UL;
        private const ulong FakeWorldBotUidMax = 710000000UL;

        private static float _nextLobbyChatGuardCheckTime = 0f;
        private static FChatInfo _cachedCanonicalOpenSourceChatInfo = null;

        private static uint GetCurrentUnixSecondsUtc()
        {
            try
            {
                DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                double sec = (DateTime.UtcNow - epoch).TotalSeconds;
                if (sec > 0.0 && sec < 4102444800.0)
                {
                    return (uint)sec;
                }
            }
            catch
            {
            }
            return 0u;
        }

        private static bool IsLocalHumanWorldSender(FChatMgr mgr, FChatPlayer sender)
        {
            if (sender == null)
            {
                return false;
            }
            if (sender.id >= FakeWorldBotUidMin && sender.id < FakeWorldBotUidMax)
            {
                return false;
            }
            ulong myUid = 0UL;
            try
            {
                if (mgr != null)
                {
                    myUid = mgr.myPlayerId;
                }
                if (myUid == 0UL)
                {
                    myUid = RoleInfoCache.playerID;
                }
            }
            catch
            {
            }
            if (myUid != 0UL)
            {
                return sender.id == myUid;
            }
            try
            {
                RoleBaseCS pb = RoleInfoCache.playerBase;
                if (pb != null && pb.szName != null)
                {
                    string myName = GameDataMgr.GetDBString(pb.szName);
                    if (!string.IsNullOrEmpty(myName) && string.Equals(sender.name, myName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        public static bool ShouldBlockLobbyWorldBotChat(FChatMgr mgr, FChatInfo info)
        {
            if (info == null)
            {
                return true;
            }
            // Strictly preserve online room chat (EChatChn.Team == 2), private, system, league, and battle channels
            if (info.chn != EChatChn.World && info.chn != EChatChn.All)
            {
                return false;
            }
            return !IsLocalHumanWorldSender(mgr, info.sender);
        }

        private static FChatInfo CreateCanonicalOpenSourceChatInfo()
        {
            FChatInfo notice = new FChatInfo();
            notice.chn = EChatChn.System;
            notice.text = ColoredLobbyChatNoticeText;
            notice.sender = new FChatPlayer(ulong.MaxValue, "系统消息");
            notice.time = GetCurrentUnixSecondsUtc();
            return notice;
        }

        private static bool SanitizeAndPinNoticeInRecord(FChatMgr mgr, FChatRecord rec, FChatInfo sharedNotice)
        {
            if (rec == null || rec.chats == null)
            {
                return false;
            }
            bool changed = false;
            int keptNoticeIdx = -1;

            for (int i = 0; i < rec.chats.Count; i++)
            {
                FChatInfo item = rec.chats[i];
                if (item == null)
                {
                    rec.chats.RemoveAt(i--);
                    changed = true;
                    continue;
                }

                string txt = item.text ?? string.Empty;
                if (item.chn == EChatChn.System && txt.IndexOf(OpenSourceNoticeKeyword, StringComparison.Ordinal) >= 0)
                {
                    if (keptNoticeIdx < 0)
                    {
                        keptNoticeIdx = i;
                    }
                    else
                    {
                        rec.chats.RemoveAt(i--);
                        changed = true;
                    }
                    continue;
                }

                if (item.chn == EChatChn.System && txt.IndexOf(LegacyOfficialWelcomeKeyword, StringComparison.Ordinal) >= 0)
                {
                    rec.chats.RemoveAt(i--);
                    changed = true;
                    continue;
                }

                if ((item.chn == EChatChn.World || item.chn == EChatChn.All) && !IsLocalHumanWorldSender(mgr, item.sender))
                {
                    rec.chats.RemoveAt(i--);
                    changed = true;
                    continue;
                }
            }

            if (rec.max < 60)
            {
                rec.max = 60;
            }

            if (keptNoticeIdx < 0)
            {
                FChatInfo toInsert = (sharedNotice != null) ? sharedNotice : CreateCanonicalOpenSourceChatInfo();
                rec.chats.Insert(0, toInsert);
                changed = true;
            }
            else if (keptNoticeIdx > 0)
            {
                FChatInfo existing = rec.chats[keptNoticeIdx];
                rec.chats.RemoveAt(keptNoticeIdx);
                rec.chats.Insert(0, existing);
                changed = true;
            }

            if (changed)
            {
                rec.overCnt = 0;
                rec.unreadCnt = 0;
                rec.countWhenBind = rec.chats.Count;
            }
            return changed;
        }

        public static void EnsureCleanLobbyWorldChatNotice(FChatMgr mgr)
        {
            try
            {
                if (mgr == null)
                {
                    mgr = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.chatMgr : null;
                }
                if (mgr == null || mgr.dicChatRecord == null)
                {
                    return;
                }

                if (!WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame && !mgr.isOpenChatPanel && mgr.curShowChn == EChatChn.Team)
                {
                    mgr.curShowChn = EChatChn.All;
                }
                if (_cachedCanonicalOpenSourceChatInfo == null)
                {
                    _cachedCanonicalOpenSourceChatInfo = CreateCanonicalOpenSourceChatInfo();
                }
                FChatInfo sharedNotice = _cachedCanonicalOpenSourceChatInfo;
                bool changedAll = SanitizeAndPinNoticeInRecord(mgr, mgr.getOrCreateChatRecord(EChatChn.All), sharedNotice);
                bool changedWorld = SanitizeAndPinNoticeInRecord(mgr, mgr.getOrCreateChatRecord(EChatChn.World), sharedNotice);
                bool changedSys = SanitizeAndPinNoticeInRecord(mgr, mgr.getOrCreateChatRecord(EChatChn.System), sharedNotice);

                if (changedAll || changedWorld || changedSys)
                {
                    BroadcastTyped1("UI_CHAT_RECEIV_NEW_CHAT", EChatChn.System);
                    if (changedWorld)
                    {
                        BroadcastTyped1("UI_CHAT_RECEIV_NEW_CHAT", EChatChn.World);
                    }
                }
            }
            catch
            {
            }
        }

        public static void OnChatMiniPanelEnable(FChatMiniPanel miniPanel)
        {
            EnsureCleanLobbyWorldChatNotice(null);
        }

        public static void OnChatPanelShowPre(FChatPanel panel)
        {
            EnsureCleanLobbyWorldChatNotice(null);
        }

        public static void ShowColdStartOpenSourceNotice()
        {
            EnsureBootstrap();
            EnsureCleanLobbyWorldChatNotice(null);
            if (_noticeShownThisLaunch || _noticeScheduledThisLaunch)
            {
                return;
            }
            if (WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame)
            {
                return;
            }
            _noticeScheduledThisLaunch = true;
            _pendingColdStartNoticeTime = Time.realtimeSinceStartup + 1.2f;
        }

        public static void TickPendingColdStartNotice()
        {
            float now = Time.realtimeSinceStartup;
            if (BattleUitls.CurrentBattle == null && now >= _nextLobbyChatGuardCheckTime)
            {
                _nextLobbyChatGuardCheckTime = now + 5.0f;
                EnsureCleanLobbyWorldChatNotice(null);
            }

            if (_noticeShownThisLaunch || _pendingColdStartNoticeTime <= 0f)
            {
                return;
            }
            if (now < _pendingColdStartNoticeTime)
            {
                return;
            }
            if (WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame || BattleUitls.CurrentBattle != null)
            {
                return;
            }

            _noticeShownThisLaunch = true;
            _pendingColdStartNoticeTime = 0f;

            try
            {
                if (UIManager.Instance != null && UIManager.Instance._interface != null)
                {
                    UIInterface mbIf;
                    if (UIManager.Instance._interface.TryGetValue("MessageBox", out mbIf) && mbIf != null)
                    {
                        mbIf.Destroyed = false;
                    }
                }
                MessageBox.Clear();
            }
            catch
            {
            }

            try
            {
                MessageBox.Show(
                    FullOpenSourceNoticeText,
                    0,
                    null,
                    null,
                    MESSAGEBOXTYPE.Single,
                    "确定",
                    string.Empty,
                    null,
                    "开源免费声明",
                    false,
                    true);
            }
            catch
            {
            }

            EnsureCleanLobbyWorldChatNotice(null);
        }
```

### 3.4 `/tmp/gemini_clean_world_chat_proto` 隔离静态门禁验证记录与清理证明
- **编译结果**：`WemobaPatcher.exe` (`mcs -warnaserror`) 与 `WemobaLanRuntime.dll` (`mcs -nostdlib -sdk:2 -target:library -optimize+ -warnaserror`) 均 `0 errors, 0 warnings`。
- **Gate 1a (`--verify-notserialized`)**：`Verified IsNotSerialized safety on all 743 promoted non-SerializeField instance fields (and preserved [SerializeField] fields).`
- **Gate 1b (`monodis --assemblyref`)**：仅依赖 `mscorlib 2.0.5.0`、`System 2.0.5.0`、`UnityEngine`、`Assembly-CSharp`、`Assembly-CSharp-firstpass`（零 `.NET 4.x`、零 `System.Core`）。
- **Gate 1c (`monodis --methodspec`)**：`WemobaLanRuntime.dll` 与 `Assembly-CSharp.dll` 跨模块泛型 `MethodSpec` 均为 `0`。
- **Gate 2 & Gate 3**：双 DLL 全量 `monodis` 反汇编（`WemobaLanRuntime.il = 29,157` 行，`Assembly-CSharp.il = 1,772,945` 行）`0 stderr`、`0 BROKEN`，运行时源码零禁用渲染方法关键字。
- **隔离清理**：`/tmp/gemini_clean_world_chat_proto` 已通过 `rm -rf` 彻底删除并校验不存在。
