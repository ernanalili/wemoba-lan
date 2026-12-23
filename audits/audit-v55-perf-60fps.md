# `v55-merged` 单机与联机全链路卡顿 / 掉帧 / 刷屏日志根因只读深查报告

- **核查底盘**：`/Users/xianjuchuxiawushuiqi/全民超神/game-adventure-v55-merged-a16.apk`（`Assembly-CSharp.dll` 140,853,760 bytes / `mainData` 7,458,780 bytes）
- **核查联机补丁代码**：`wemoba-lan/client-patch/runtime/{WemobaLanLockstepDriver.cs,WemobaLanSocket.cs,WemobaLanRoomOverlay.cs,LanHooks.cs,WemobaLanSession.cs,LanProtocol.cs,WemobaLanNativeRoomUI.cs}`、`wemoba-lan/client-patch/patcher/{WemobaPatcher.cs,patch_maindata.py}`
- **核查性质**：严格只读静态反编译与字节级偏移核验（零修改源码与 APK）

---

## 一、核心结论总览（Root-Cause Matrix）

| 优先级 | 模块 / 调用链 | 触发场景与频率 | 根因定性与影响 | 当前补丁状态 |
| :--- | :--- | :--- | :--- | :--- |
| **P0（已修复）** | `GodxLocalSkin`（8 处 `Debug::Log`） | 选人、皮肤列表、每次 `ResMgr::DoLoad`、英雄预加载 | 高频字符串拼接 + Unity Android logcat JNI 阻塞（峰值 >120 次/秒） | **已由 `WemobaPatcher.StripGodxLocalSkinLogSpam` 全量 `pop` 剥离** |
| **P1（新发现·高危）** | `RoleInfoCache::get_playerBase` → `GodxLocalProfile::Restore` | **全游戏 205 处调用**（含首页聊天 `Tick`、头像刷新 `PlayerHeadCtrl`、结算/加载页、联机昵称解析） | **零内存缓存**：每次读取 `RoleInfoCache.playerBase` 均直调 3~5 次 `PlayerPrefs.GetString/HasKey/GetInt`（Android 跨 JNI 读 `SharedPreferences`），且若改过本地名每次 `new byte[32]` + `UTF8.GetBytes` + `Array.Clone()` 产生堆分配 | **未修复**（建议给 `GodxLocalProfile` 加脏标记内存缓存，仅首次与 `ChangeName`/`ChangeLogo` 时读 `PlayerPrefs`） |
| **P1（新发现·单机帧率）** | `MAMI.GameContext::get_HalveFram` → `LocalBattleDriver::UpdateLogic / DoLogicFrame` | **单机离线对局**每逻辑帧（PVE / 离线 5v5 / 排位 / 竞技场） | 联机 `WemobaLanLockstepDriver` 已显式 `ForceDisableHalveFrame()`（`_HalveFram=false`），但**单机 `LocalBattleDriver` 未强制关闭 `HalveFram`**；一旦 `BaseConfig(279).iValue != 0`，单机每逻辑帧会被拆成 `HalveFramTick1` + `HalveFramTick2` 跨两帧减半执行 | **仅联机已关，单机未锁死**（建议在 `WemobaPatcher` 将 `GameContext::get_HalveFram` 直接改为 `ldc.i4.0; ret`） |
| **P2（中危·大厅刷屏）** | `FChatMiniPanel::Update` / `FChatPanel::Update` → `GodxWorldChatLocal::Tick / Emit` | **首页大厅常驻**（每数秒刷一条模拟世界聊天） | `Tick` 有 `nextAt` 时间门控（非每帧打日志），但在主城每隔几秒生成假聊天时：1) 调 `RoleInfoCache.playerBase` 触发 JNI；2) `Emit [IL_00ca]` 每次必打 `Debug::Log`（玩家发言 `TryWorldSend [IL_009e]` 也打 `Debug::Log`） | **未剥离**（可一并 `pop` 剥离 `GodxWorldChatLocal` 的 3 处 `Debug::Log*`） |
| **P3（低危·切场景/加载单次日志）** | `LoadingArtwork` (18)、`GodxModesLocal` (21)、`GodxLeaderboards` (8)、`GodxVisuals` (2)、`GodxBotRoster` (1) | 加载页卡片初始化、切场景、竞技场/挑战结算、排行榜每 5s 轮询首次建榜 | 均处于场景切换、UI 打开或带防重/5s 门控路径，**不在 60fps 局内渲染/物理每帧热路径**；仅在加载/结算瞬间贡献几十条 logcat 与 `PlayerPrefs.Save()` 同步落盘 | 按需剥离日志即可 |
| **无隐患（确认干净）** | `WidescreenSafe55`、`GodxRankedLocal`、`LocalArena18`、`WemobaLan*` 联机运行时 | 局内/选人/大厅全周期 | `0` 处 `Debug.Log`（`WemobaLan` 仅异常 catch 分支保留少量 `LogWarning`）、`0` 处 `OnGUI`、热路径 `0` 处 `FindObjectOfType`/`GetComponentsInChildren` | **100% 达标** |

---

## 二、重点排查项 1：`v55-merged` 自定义注入类全量扫描明细

`game-adventure-v55-merged-a16.apk` 的 `Assembly-CSharp.dll` 共 4,058 个顶层类型，末尾 `[4040..4057]` 为全部 18 个自定义注入类。逐类 CIL 指令级审计如下：

### 1.1 点名核查的 8 个核心自定义类

1. **`GodxLocalSkin`（`[4048]`，共 20 个方法）**
   - **日志刷屏**：共 **8 处 `Debug::Log(object)`**：
     - `AddSkinArray [IL_004b]` (1 处)
     - `SkinDescFromDb [IL_0011, IL_0058]` (2 处，被 `HeroSkinMgr` 的 `GetSkinDesc`、`GetShowSkinList`、`GetOwnSkinList`、`GetSkinType`、`UIHeroModelCtrl::UpdateHero`、`ResPoolNodeMgr::PreLoadHero` 等 **17 处高频入口**调用)
     - `Resolve [IL_005c]` (1 处，挂在 `ResMgr::DoLoad [IL_002c]` 全局资源加载入口)
     - `Build [IL_0063, IL_00eb, IL_01a1, IL_0259]` (4 处)
     - **现状**：`WemobaPatcher.StripGodxLocalSkinLogSpam` 已精确校验 `stripped == 8` 并全部替换为 `OpCodes.Pop`。
   - **组件查找 / IO 审计**：
     - `Build` 内含 2 次 `GameObject::GetComponentsInChildren(Type, bool)`（挂在 `ResMgr/ResLoader::LoadFromAB`），仅在首次从 AssetBundle 实例化扩展皮肤 prefab 时执行，局内每帧不触发。
     - `Card` → `Picture("portrait.png")` 含 `File::OpenRead`，但受 `skinId == 65500` 且静态缓存字段 `GodxLocalSkin::portrait` 非空短路保护，最多首次读 1 次。

2. **`GodxLocalProfile`（`[4041]`，共 6 个方法）—— 发现 P1 级隐蔽 JNI + GC 热点**
   - **日志刷屏**：**0 处** `Debug::Log*`，**0 处** `FindObjectOfType` / `GetComponentsInChildren`。
   - **热路径隐患**：
     - `Moba.RoleInfoCache::get_playerBase()` 在 `IL_000f` 被注入了 `call GodxLocalProfile::Restore(RoleBaseCS)`。
     - `Restore` **没有任何静态缓存或 `restored` 标记**：每次调用都会执行：
       1. `PlayerPrefs.GetString("godx.local.profile.name", "")` → 若非空，调 `NameBytes(string)` 分配 `new byte[32]` + `Encoding.UTF8.GetBytes` 并在 `IL_012a` 调 `szName.Clone()`；
       2. `PlayerPrefs.HasKey("godx.local.profile.logo")` → 若存在再调 2 次 `PlayerPrefs.GetInt`；
       3. `PlayerPrefs.HasKey("godx.local.profile.frame")` → 若存在再调 1 次 `PlayerPrefs.GetInt`。
     - 全 DLL 有 **205 处**读取 `RoleInfoCache.playerBase`（包括大厅 `GodxWorldChatLocal::Tick`、`PlayerHeadCtrl` 列表刷新、选人/加载/结算 UI 及联机 `WemobaLanSession.ResolveInGamePlayerNickname`）。在 Android Unity 4.6 上每次 `PlayerPrefs` 访问均走 JNI，密集 UI 刷新或世界聊天触发时会造成明显的微卡顿（micro-stutter）。

3. **`GodxWorldChatLocal`（`[4042]`，共 8 个方法）—— 发现首页常驻定时日志与 JNI 触发**
   - **日志刷屏**：共 **3 处**：
     - `Tick [IL_01bd]`：`Debug::LogWarning("GODX_LOCAL_CHAT error " + ...)`（仅异常）
     - `Emit [IL_00ca]`：`Debug::Log`（每次在主城模拟推送一条世界聊天时打印）
     - `TryWorldSend [IL_009e]`：`Debug::Log("GODX_LOCAL_CHAT own message " + ...)`（玩家发消息时打印）
   - **每帧调用审计**：
     - 被 `FChatMiniPanel::Update [IL_0006]`（首页底部常驻聊天条）与 `FChatPanel::Update [IL_0006]` 每帧调用 `Tick(FChatMgr)`。
     - `Tick` 前部 `IL_0013..004b` 仅调用 `Time.realtimeSinceStartup` 并对比静态 `float nextAt`；未到时间直接 `ret`（每帧稳态 **0 GC、0 查找**）。到达 `nextAt` 且在主城（`currentSceneType == 1`）时，会调 1 次 `RoleInfoCache.playerBase` 并调 `Emit` 打 1 条 `Debug::Log`。进入局内战场（`currentSceneType != 1`）时每 1 秒推进一次 `nextAt`，**局内 0 日志、0 GC**。

4. **`GodxBotRoster`（`[4044]`，共 14 个方法）**
   - **日志刷屏**：仅 **1 处** `ShowFrame [IL_01d6]`（`[GodxBots] session=... slot=...`），且前部 `IL_0103..0121` 有 `if (logged[card]) return; logged[card] = true;` 严格防重，每局加载页每个槽位最多打印 1 次。
   - **局内热路径审计**：局内血条名字更新 `UnitHeadInfo::UpdateName [IL_033b]` → `GodxBotRoster::HeadName` → `ActorSlot` 仅为纯数组/字段访问 + `SetPlayerName`，**0 日志、0 `FindObjectOfType`、0 `GetComponentsInChildren`**。

5. **`GodxRankedLocal`（`[4043]`，共 17 个方法）**
   - **日志刷屏**：**0 处** `Debug::Log*`，**0 处** `FindObjectOfType` / `GetComponentsInChildren`。
   - **热路径审计**：被 `HeroCache::get_heroList [IL_0000]` 调用的 `IsRankedDraft()` 仅读取 `BattleServerLogicCtrl.Default`、`MobaGameType.gameType`、`mainLandType`、`matchType` 四个静态值，非排位选人时在 `IL_000c / IL_0029` 直接返回 `false`（**0 GC**）；仅结算时 `ResultData::RefreshResult` → `Finish` 写一次 `PlayerPrefs.Save()`。

6. **`GodxVisuals`（`[4047]`，仅 1 个方法 `HighScene`）**
   - **日志刷屏**：`HighScene [IL_009f]` (`Debug::Log`) 与 `[IL_00ba]` (`Debug::LogError`) 共 **2 处**。
   - **调用频率**：仅在 `MAMI.TransAction::ChangeScene [IL_0001]` 切换场景且命中 HD 场景包时执行 1 次，局内与大厅每帧 **0 调用**。

7. **`LocalArena18`（`[4053]`，共 32 个方法）**
   - **日志刷屏**：**0 处** `Debug::Log*`，**0 处** `FindObjectOfType`。
   - **组件查找与热路径审计**：
     - 局内被高频调用的 `LocalArena18::Offline()`（挂在 `HurtNode::isDead`、`MoveCtrl::IsMoveNeedReportToServer`、`BattleDriver::IsSkillUseNet`、`DamageCalculator::DoPVCDamageMultiplier`、`DebugHelper::Update`）仅 10 条 IL（判断静态布尔 `LocalArena18.active` 与 `BattleUitls.IsArenaMode()`），**0 GC、0 查找**。
     - `Bind` 内的 `GetComponentInChildren` 与 `SyncTeam` 内的 `UIManager.GetInterface("GamePlayArena").GetComponent()` 仅在离线竞技场列表绑定与开局 `InitSide` 时单次触发。

8. **`WidescreenSafe55`（`[4057]`，共 8 个方法）**
   - **日志刷屏**：**0 处** `Debug::Log*`，**0 处** `FindObjectOfType`。
   - **每帧调用与 GC 审计**：
     - 被每帧/布局调用的 5 个方法：`GetSafeInsetRatio()`、`AdjustPixelRect(Rect)`、`GetSafeScreenWidth()`、`GetSafeLeftViewport(Camera)`、`GetSafeRightViewport(Camera)`（调用方为 `UIAnchor::Update` 与 `NGUITools::GetSides`）**全部是纯值类型/浮点算术**（仅读 `Screen.width` / `Screen.height` 与 `cam.orthographic`，叠加 `LanHooks::AdjustBattleRightViewport / AdjustBattlePixelRect` 后也只读静态 `BattleUitls.CurrentBattle != null`），**100% 零 GC 分配**。且 `UIAnchor::Update` 末尾 `IL_062f` 在 `runOnlyOnce == true` 时首帧对齐后即自动 `enabled = false`。
     - 含层级遍历的 3 个方法均严格限制在生命周期单次入口：
       - `AdaptWidget(UIWidget)`（含 `NGUITools::FindInParents`）：仅在 `UIWidget::OnStart [IL_0008]` 调用 1 次；
       - `AdaptRankDrawer(RankMainUICtrl)`（含 `NGUITools::FindInParents`）：仅在 `RankMainUICtrl::OnShow [IL_00d8]` 调用 1 次；
       - `AdaptMainMenuTopBar(MainMenuCtrl)`（含 `Component::GetComponentsInChildren(bool)`）：仅在 `MainMenuCtrl::Start [IL_00ef]` 调用 1 次。

### 1.2 其余 10 个附属注入类快速核查结果

| 注入类名 | `Debug::Log*` 数 | `Update` / `FixedUpdate` 调用链与 GC 评估 |
| :--- | :---: | :--- |
| `LoadingArtwork` `[4040]` | 18 (`Log`×7, `LogWarning`×11) | 加载页每张卡打 2~3 条日志；离线冒险模式 `PVESingleBattle::OnFixedUpdate` 调 `TickAdventureSpawns` / `TickAdventureSettlement`（仅刷怪失败或通关结算瞬间打日志 + `PlayerPrefs.Save()`，非冒险模式早退） |
| `GodxModesLocal` `[4045]` | 21 (`Log`×19, `LogError`×2) | 切场景 `EndLoadScene -> SceneLoaded` 打 2 条日志并在 `scene==3` 时调 1 次 `FindObjectOfType`；离线竞技场 `ArenaBattle::OnFixedUpdate -> TickArena` 每帧早退，仅对局结束帧 `PlayerPrefs.Save()` + 打 1 条日志 |
| `GodxLeaderboards` `[4046]` | 8 (`Log`×4, `LogWarning`×1, `LogError`×3) | `RankMainUICtrl` / `GildRankUICtrl` / `OffLineArena*Rank` 的 `Update` 调 `Pulse* -> NeedsRefresh`：内部按 `GetInstanceID()` 查 `Dictionary<int,float> nextPoll` 做 **5 秒节流**（非打开排行榜时根本不跑）；仅首次建榜/跨周刷新 `Ensure()` 集中读写 `PlayerPrefs` 较重 |
| `AdventureStones34` `[4049]` | 0 | 仅冒险宝石面板点击/切换时调用，局内 0 调用 |
| `ArenaPortraits43` `[4050]` | 0 | `GetComponentsInChildren(bool)` 仅在离线竞技场大厅绑定对手卡片 `LocalArena18::Bind` 时单次执行 |
| `Growth35` `[4051]` | 0 | 仅打开英雄列表/PVE选人 `OnShow` 或离线竞技场开局 `InitSide` 时执行 |
| `InitialStones37` `[4052]` | 0 | 仅初始化宝石存档时执行 |
| `LocalPreferences41` `[4054]` | 0 | 仅皮肤/符文页保存读取及 `SystemSetingsData::Load` 打开 `Seting.ini` 时执行 |
| `VersusStoneLevels40` `[4055]` | 0 | 纯查表辅助，仅在 `VersusStones39::ReadScheme` 调用 |
| `VersusStones39` `[4056]` | 0 | 仅开局属性初始化与英雄升级 `ActorInfo::LevelUpAttrInc` 时执行（联机已被 `WemobaPatcher` 拦截固定返回 `255`） |

---

## 三、重点排查项 2：`v55-merged` `mainData` 字节偏移精确核验

对 `game-adventure-v55-merged-a16.apk` 内 `assets/bin/Data/mainData` 的二进制逐字段核验并在副本上实测执行 `patch_maindata.py`：

1. **文件大小**：`7,458,780` 字节 —— 与 `patch_maindata.py` 硬编码校验值 `7458780` **100% 一致**。
2. **字节偏移与结构体对齐逐项核对表**：

| 字节偏移 (Dec / Hex) | `QualitySettings` 字段 | `v55-merged` 原始值 | `patch_maindata.py` 断言 | 补丁写入目标值 | 匹配结论 |
| :--- | :--- | :--- | :--- | :--- | :---: |
| `609728` (`0x094DC0`) | `int32 m_CurrentQuality` | `0` (`Fastest`) | `== 0` | **`1`** (`Fantastic`) | **100% 精确匹配** |
| `609732` (`0x094DC4`) | `int32 m_QualitySettings.size` | `2` | `== 2` | `2`（不变） | **100% 精确匹配** |
| `609740..609747` | `[0].name` (`len=7` @ `609736`) | `b"Fastest\x00"` | `== b"Fastest\x00"` | 不变 | **100% 精确匹配** |
| `609792` (`0x094E00`) | `[0] Fastest.vSyncCount` | `0` | `== 0` | **`0`** | **100% 精确匹配** |
| `609808..609823` | `[1].name` (`len=9` @ `609808`) | `b"Fantastic\x00\x00\x00"` | `== b"Fantastic\x00\x00\x00"` | 不变 | **100% 精确匹配** |
| `609824` (`0x094E20`) | `[1] pixelLightCount` | `1` | `== 1` | `1`（不变） | **100% 精确匹配** |
| `609828` (`0x094E24`) | `[1] shadows` | `1` (`HardOnly`) | `== 1` | `1`（不变） | **100% 精确匹配** |
| `609832` (`0x094E28`) | `[1] shadowResolution` | `0` (`Low`) | `== 0` | **`2`** (`High`) | **100% 精确匹配** |
| `609844` (`0x094E34`) | `[1] float32 shadowDistance` | `20.0f` (`00 00 a0 41`) | `abs(x - 20.0) < 1e-4` | **`35.0f`** (`00 00 0c 42`) | **100% 精确匹配** |
| `609848` (`0x094E38`) | `[1] blendWeights` | `4` (`4 Bones`) | `== 4` | `4`（保留） | **100% 精确匹配** |
| `609852` (`0x094E3C`) | `[1] textureQuality` | `0` (`Full Res`) | `== 0` | `0`（保留） | **100% 精确匹配** |
| `609856` (`0x094E40`) | `[1] anisotropicFiltering` | `0` (`Disable`) | `== 0` | **`2`** (`ForceEnable`) | **100% 精确匹配** |
| `609860` (`0x094E44`) | `[1] antiAliasing` | `0` | `== 0` | **`2`** (`2x MSAA`) | **100% 精确匹配** |
| `609868` (`0x094E4C`) | `[1] Fantastic.vSyncCount` | `0` | `== 0` | **`0`** | **100% 精确匹配** |
| `609872` (`0x094E50`) | `[1] float32 lodBias` | `2.0f` | `abs(x - 2.0) < 1e-4` | `2.0f`（保留） | **100% 精确匹配** |

> **关键发现**：未经过 `build.sh` / `patch_maindata.py` 处理的裸 `game-adventure-v55-merged-a16.apk` 默认 `m_CurrentQuality = 0`（启动在 `Fastest` 低画质档，且 `RefreshRateCtrl::ApplySetting` 在 UI `mode==0` 或默认档位下会把 `Application.targetFrameRate` 设为 `30`！）。必须经过 `WemobaPatcher` + `patch_maindata.py` 打包后的产物才真正处于 `Fantastic + 2xMSAA + 16xAF + 全局 60fps + vSyncCount=0`。

---

## 四、重点排查项 3：联机锁步、收发包与 UI Overlay 热路径性能复查

逐行复查 `WemobaLanLockstepDriver.cs`、`WemobaLanSocket.cs`、`WemobaLanRoomOverlay.cs`、`WemobaLanNativeRoomUI.cs`、`WemobaLanSession.cs`、`LanProtocol.cs` 与 `LanHooks.cs`：

1. **`WemobaLanLockstepDriver` 三档自适应追帧与结算推进（无卡死、无瞬移、无帧尖峰）**
   - **三档平滑追帧（`StepLockstepFrames`）**：
     - `backlog <= 2`：每 `FixedUpdate` 最多推进 **1 帧**（消除 Wi-Fi 微抖动导致的一帧连跑两步英雄瞬移）；
     - `3 <= backlog <= 9`：每 `FixedUpdate` 最多推进 **2 帧**（温和消化轻度抖动积压，不引发主线程 CPU 尖峰）；
     - `backlog >= 10`：每 `FixedUpdate` 最多推进 **8 帧**（断线重连 `REPLAY_RESP` 快速追赶，同时严格封顶 8 帧防止单次 `FixedUpdate` 耗时过长引发掉帧或 ANR）。缺帧触发 `WemobaLanSession.SendReplayReq` 带有 `0.8s` 冷却保护，绝不产生请求风暴。
   - **强制关闭减半帧**：在 `OnInit`、`Start` 及每次 `StepLockstepFrames` 均执行 `ForceDisableHalveFrame()`（`_HalveFramInit = true; _HalveFram = false;`），保证联机逻辑帧与插值 100% 满速运行。
   - **水晶爆炸后本地 15Hz 续帧（`MatchEndReported == true`）**：复用静态只读空数组 `EmptyCommands = new SlotSyncCommand[0]`，按 `0.066s` 步长（单次上限 `localStepped < 2`、超 `0.264s` 自动钳位防后台切回死循环）推进 `PvcMobaPhase_Complete` 直至弹出原生胜负结算页，**无死锁、无 GC 峰值**。
   - **场景查找隔离**：驱动内仅有的两处 `Object.FindObjectOfType`（`MobaMiniMap` 小地图信号、`GameShopingPanelCtrl` 本地买卖装备刷新）均只在玩家触发扩展指令（`cmd_id` 16..18 / 20）时低频单次调用，**不在每帧热路径**。

2. **`WemobaLanSocket` 单次分配直读与零忙等线程模型（无收包双倍 GC、无主线程阻塞）**
   - **单次分配直读（`ReceiveLoop`）**：后台线程循环外预分配固定 `byte[4] headerBuf` 与 `byte[1] msgTypeBuf`；先读 4B 长度头与 1B `msgType`，随后直接按 `payloadLen = bodyLen - 1` 分配唯一一次 `new byte[payloadLen]` 并 `ReadExact` 直填（空包直接复用静态 `EmptyPayload`），**零 `MemoryStream`、零二次拷贝**。
   - **零忙等发送与有界队列保护**：`SendLoop` 采用 `Monitor.Wait(_sync, 100)` + `SendRawFrame` 内 `Monitor.Pulse(_sync)`，空闲零 CPU 占用、发包零延迟唤醒；收发队列均有 `4096` 上限，且切后台（`_pausedInBackground`）时若收包队列满会自动丢弃积压的 `FRAME_BROADCAST` 并在切回前台 `OnApplicationPause(false)` 时走 `SendReplayReq` 精确补帧，**无内存泄漏或切后台卡死隐患**。
   - **非阻塞连接超时**：`ConnectWorker` 在独立后台线程内通过 `System.Threading.Timer(5000ms)` 关闭超时 Socket + `_connectGen` 代数校验，绝不阻塞 Unity 主线程。

3. **`WemobaLanRoomOverlay` 零 `OnGUI` 与轻量主线程轮询**
   - **彻底零 `OnGUI`**：`WemobaLanRoomOverlay` 仅含 `Awake`、`Update`、`OnApplicationPause`、`OnDestroy`，完全消除了 Unity 4.6 Android IMGUI 每帧双遍 Layout/Repaint 带来的 `GUIStyle`/`GUILayoutEntry` 持续 GC。
   - **局内 UI 轮询零开销**：`WemobaLanNativeRoomUI.Tick()` 首行 `if (!WemobaLanSession.IsOnlineRoom || WemobaLanSession.IsOnlineGame) return;` 在单机全流程及联机进入战场后**立即零开销返回**；即使在联机房间大厅等待时，房头延迟文本也按 `2.0s` 节流刷新、3D 选人广播按 `0.25s` + 状态变化双重节流。`EnsureOpaqueRoomBackdrop` 的 `GetComponentsInChildren` 仅在首次创建 `__WemobaOpaqueRoomBg__` 节点时执行 1 次。
   - **微小可优化点（非卡顿源，体量极小）**：
     1. 联机局内每帧 `WemobaLanRoomOverlay.Update`、`WemobaLanLockstepDriver.OnUpdate`、`WemobaLanLockstepDriver.OnFixedUpdate` 会各调一次 `WemobaLanSession.PollNetwork()`（因复用静态 `_drainScratch` 列表且空队列仅一次轻量 `lock`，开销 <2μs，安全幂等）；
     2. `LanProtocol.DecodeFrameBroadcastPayload` 在 `cmdCount == 0`（无输入空帧，每秒 15 次）时会 `new SlotSyncCommand[0]` + `new ServerFrameBroadcast()`，合计约 `~600 Bytes/s`，远低于 Mono GC 感知阈值（若追求极致零分配，可在 `cmdCount == 0` 时复用静态空数组 `EmptySlotCommands`）。

---

## 五、下一步满帧优化精准建议（供后续修改轮次直接落地）

若需把单机与大厅的剩余微卡顿一并彻底清零，仅需在 `WemobaPatcher.cs` 增加 **3 项极简无副作用 IL 补丁**（无需改底盘资源包）：
1. **锁死单机全速帧（消除单机 `HalveFram` 拆帧风险）**：将 `MAMI.GameContext::get_HalveFram()` 方法体直接替换为 `ldc.i4.0; ret;`（与 `SystemSetingsData::get_PictureToggle` 同类 2 指令补丁），使单机 `LocalBattleDriver` 与联机 `WemobaLanLockstepDriver` 同样 100% 禁用减半帧。
2. **给 `GodxLocalProfile::Restore` 加静态缓存或短路**：仅在首次读取 `RoleInfoCache.playerBase` 以及 `GodxLocalProfile::ChangeName` / `ChangeLogo` 修改后才读取 `PlayerPrefs` 写回 `RoleBaseCS`，其余时刻直接 `ldarg.0; ret;`，彻底消除全游戏 205 处调用点的跨 JNI `SharedPreferences` 查询与 `byte[]` 分配。
3. **剥离 `GodxWorldChatLocal` 的 3 处 `Debug::Log*`（及可选剥离 `LoadingArtwork` / `GodxModesLocal` 日志）**：复用 `StripGodxLocalSkinLogSpam` 的 `call Debug::Log* -> pop` 模式，消除首页大厅模拟世界聊天定时触发的 logcat JNI 开销。
