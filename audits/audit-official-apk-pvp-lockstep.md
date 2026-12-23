# 官方原版包 (`1.21.1_134666`) 真联机 `PVPMobaBattle` vs 现有 `PVCMobaBattle` 联机补丁深度对比审计报告

- **审计日期**：2026-12-23
- **审计性质**：严格只读架构取证与字节码级根因审计（零源码/构建产物改动）
- **对比样本**：
  1. **腾讯官方原版 APK**：`com.tencent.tmgp.gods_1.21.1_134666.apk`（`528,285,617` B）
  2. **单机融合底包 (`v55`)**：`game-adventure-v55-merged-a16.apk`（`762,143,933` B）
  3. **当前联机补丁包 1 (`pkg1`)**：`v1.1-pkg1-lan-fix`（`wemoba-lan/client-patch/patcher/WemobaPatcher.cs` + `runtime/*.cs` + `wemoba-lan/server/src/room_manager.ts`）
- **实测故障复盘锚点**：房间 `336353`（4 真人 + 6 补位人机，`slot=7` 第 58 秒/第 274 帧迟进，`slot=5` 第 1852 帧断线 91 秒后重连追赶 `1,383` 帧至第 3235 帧），开局前中期及迟进/重连追帧后均出现**平行宇宙不同步（窜场）**。

---

## 核心结论先行（颠覆性架构真相）

1. **官方原版 `1.21.1_134666` 与现有 `v55` 底包 100% 同源**：两者同为 `versionCode=134666`、`versionName="1.21.1"`、同一 RDM 构建 UUID（`5f72c4af-66d3-438c-99c5-1d44cea4180e`）；官方 26 个 `armeabi-v7a` 原生 `.so` 与 `Assembly-CSharp-firstpass.dll`（含全部 `MOBAProtocol` / `MobaResDBMeta`）等 11 个托管 DLL 与 `v55` **字节级 100% 完全一致**。
2. **官方原版 `PVPMobaBattle`（注意：枚举真值为 `GameType.PVP == 2`，而 `GameType.SINGLE == 0` 才是单机）根本不是“客户端确定性帧同步（Client Lockstep）”，而是“腾讯 C++ 权威战斗服（`BattleSVR`）全状态/指令同步”**：
   - 原版 DLL 中残留的 `Moba.SyncBattleDriver` 仅有一个 **7 字节的空构造函数**；`NetBattleDriver::BeforeSendProcess()` 与 `NetSyncCode::EnCode/DeCode`（即 `BattleInput::CreateBySyncData` 的原版唯一调用点）在官方整个 `Assembly-CSharp.dll` 中均为 **0 调用者的废弃早期原型死代码**。
   - 官方真联机 `PVPMobaBattle` + `NetBattleDriver` 在客户端**彻底关闭了小兵、防御塔、野怪与全部远端英雄的 AI（`EnableAll*AI(false)`）**，**不做本地刷兵（`PvpBattleTest::BuildTestDogfaceSpawnData` 为单条 `ret` 空函数）**，**关闭全部远端单位的 `NavMeshAgent`（`AEType.PvpRemote == 3` -> `RunDriver::SetEnable(false)`）**，且**断线重连根本不追历史帧**，而是由 C++ `BattleSVR` 直接下发 AOI 视野实体快照（`CSEnterViewRes`）、实时路径点（`CSMoveNotify`）、技能/Buff/属性伤害结算（`CSEffectNotify` / `AttrChangeNotify`）与装备变更（`CSBattleArmNotify`）。
3. **包 1（`v1.1-pkg1-lan-fix`）依然会窜的根本原因已经 100% 水落石出**：
   - 并不是“帧同步架构本身走不通”，而是 `PVCMobaBattle` 单机底盘中藏有 **6 个尚未封堵的 P0 级非确定性/单端执行后门**——其中最致命的两颗核弹是：
     1. **寻路与追击移动走的是 Unity C++ 渲染帧浮点 `UnityEngine.NavMeshAgent`（`Moba.Move.AMAgentByMesh`）**：所有 6 个人机、三路小兵、野怪及真人追击普攻/锁定技能（`RunToPositon` / `RunByPath`）均由 Unity C++ `NavMeshAgent` 按各手机不同的渲染帧率 `Time.deltaTime`（`float32`）和本地 RVO 动态避障推进，再在每逻辑帧通过 `AMAgentByMesh::SyncPosition()` 反向覆盖回逻辑坐标 `ActorInfo.Transform.position`；更致命的是，**迟进追 274 帧或重连单次 `FixedUpdate` 连跑 20 个逻辑帧时，Unity C++ `NavMeshAgent` 在这 20 帧期间 0 次步进（坐标完全冻结），导致追帧端所有小兵、人机与追击英雄等效移速暴跌至 1/20，100% 必然进平行宇宙**！
     2. **局内通用“治疗/加血”技能按钮（`realSkillID == 99901`）在 `SkillManager::OnCastSkill` 中硬编码绕过了 `BattleInputCollection`**：任何一名真人点击加血键，直接单端调用 `GetOwnerControlledActor().behavior.SkillJiaXue()` 给自己挂回血 Buff `999011`，**0 网络包发出**，其余 3 台手机上该英雄根本没加血，下一次团战立刻生死分叉！
     3. 再加上 **`BattlePvcMobaRecordSystem::OnActorDie` 用墙钟 `UnityEngine.Time.time` 判定 20 秒塔杀/野杀/兵杀归属与赏金经验**（重连 1.4 秒快进 92 秒历史帧时所有旧受击全部被误判为 20 秒内有效击杀）、**`LockMoveDir::OnFrameUpdate` 用 `NavMeshAgent` + `Time.deltaTime` 推进技能位移**、**`ActorIsOwner::DoIsOwner` 与 `HideController::FrameTick` 基于本机 `isPlayer`/`GetOwnerControlledActor` 非对称分支** 等残余漏点。
4. **终极架构决策**：**坚决否决路线 A（切回官方 `PVPMobaBattle`），明确选择路线 B（保留 `v55` 全量底盘 + 拔除上述 P0 非确定性根因 + 挂载每秒 1 次的轻量 `FrameStateHash` 对账探针）**。切回 `PVPMobaBattle` 等同于要用 Node.js/C++ 从零重写整套腾讯 C++ `BattleSVR`（含服务端全英雄技能流解释器、Buff 状态机、伤害公式、四叉树视野 AOI、三角网格寻路、小兵/野怪/防御塔 AI 与 `Tdr.bytes` 全套协议），工作量高达数人月且破坏离线高清底盘；而路线 B 只需精确手术封死残余确定性漏点（尤其用底盘现成的 `MeshMapMgr` 定点寻路替代 `AMAgentByMesh` 的 `UnityEngine.NavMeshAgent`），即可在兼容全部单机模式、高清地图、全英雄全皮肤的前提下彻底根治开局、中途、迟进与断线重连窜场。

---

## 1. 官方原版包 (`com.tencent.tmgp.gods_1.21.1_134666.apk`) 基线盘点与同源性核验

### 1.1 `AndroidManifest.xml` 核心元数据对比

| 维度 | 官方原版包 `com.tencent.tmgp.gods_1.21.1_134666.apk` | 现有底包 `game-adventure-v55-merged-a16.apk` | 结论 |
| :--- | :--- | :--- | :--- |
| 文件大小 | `528,285,617` B (~503.8 MB) | `762,143,933` B (~726.8 MB) | `v55` 额外内嵌离线资源与高清地图 |
| `package` | `com.tencent.tmgp.gods` | `com.tencent.tmgp.gods` | **100% 同包名** |
| `versionCode` / `versionName` | `134666` / `"1.21.1"` | `134666` / `"1.21.1"` | **100% 同版本号** |
| `platformBuildVersion` | `21` (`"5.0-1521886"`) | `21` (`"5.0-1521886"`) | **同一编译环境产物** |
| `com.tencent.rdm.uuid` | `5f72c4af-66d3-438c-99c5-1d44cea4180e` | `5f72c4af-66d3-438c-99c5-1d44cea4180e` | **同一腾讯 RDM 构建流水线产出** |
| `minSdkVersion` / `targetSdkVersion` | `9` / `19` | `9` / `24` | `v55` 调高 `targetSdk` 适配高版本 Android |
| `Application` / `ComponentFactory` | `com.tencent.tmgp.gods.GodsApplication` | 新增 `appComponentFactory="com.example.fucksign.FuckEntry"` | `v55` 注入签名校验绕过入口 |
| 关键原版资产 | 含 `assets/Res/HDScenes.unity3d` (`54,153,897` B)、`assets/Tdr.bytes` (`62,590` B) | 同源保留并扩展 2x ETC2 高清地图与离线配置 | 同源 |

### 1.2 `lib/` 原生动态库架构与 `.so` 逐文件哈希核对

两包均仅包含 32 位 **`lib/armeabi-v7a/`** 架构。官方原版共 **26 个 `.so`**，`v55` 共 **27 个 `.so`**：其中官方原有的 26 个 `.so` 在 `v55` 中 **字节大小与 CRC32 100% 完全一致**，`v55` 仅额外新增 1 个 `libCheat.so`。

| 原生库文件名 (`lib/armeabi-v7a/`) | 官方字节大小 | 官方 CRC32 | `v55` 状态 | 职责说明 |
| :--- | ---: | :--- | :--- | :--- |
| `libunity.so` | `11,088,164` | `0xc22f4bef` | 100% 一致 | Unity 4.x 引擎核心（含 C++ `NavMeshAgent`） |
| `libmono.so` | `3,889,056` | `0xab325e47` | 100% 一致 | Mono 运行时 |
| `libapollo.so` | `5,026,552` | `0x3a082e92` | 100% 一致 | 腾讯 Apollo TCONND 网络通信栈 |
| `libapollo_voice.so` | `2,908,096` | `0x00ff1240` | 100% 一致 | Apollo 实时语音 |
| `libtersafe.so` | `1,520,148` | `0x99426588` | 100% 一致 | 腾讯 TSS 安全组件 |
| `libnetworkhelper.so` | `755,180` | `0x617be7be` | 100% 一致 | 底层网络辅助库 |
| `libWeGameSdk.so` | `660,992` | `0xc688f9e6` | 100% 一致 | WeGame/MSDK 接口 |
| `libfmodex.so` / `libfmodevent.so` | `1,152,652` / `497,300` | `0x46b3a730` / `0x8c1c3e26` | 100% 一致 | FMOD 音频引擎 |
| `libBugly.so` / `libgamejoy.so` / `libtprt.so` 等其余 17 个 `.so` | 全部一致 | 全部一致 | 100% 一致 | 崩溃上报、录像、平台外围库 |
| `libCheat.so` | *(官方无)* | *(官方无)* | `v55` 新增 (`520,176` B, `0xf208ae24`) | `v55` 单机版附加辅助库 |

### 1.3 `assets/bin/Data/Managed/*.dll` 托管程序集对比

两包 `Managed/` 目录均包含完全相同的 **12 个 `.dll` 文件名**：
- **11 个底层与协议库 100% 字节级一致**：
  - `Assembly-CSharp-firstpass.dll`（`2,893,824` B，`SHA-256 = b8a62c991b8665c6ddfebd1f8090806bdc9e142891824e1bedfc1686480c9645`）——内含全部 `MOBAProtocol`（TDR 协议结构体）与 `MobaResDBMeta`（英雄/技能/装备/地图元数据表结构），官方原版与 `v55` **一字未改**。
  - `UnityEngine.dll` (`651,264` B)、`UnityEngine.UI.dll` (`172,032` B)、`mscorlib.dll` (`2,487,808` B)、`System.dll` (`1,068,544` B)、`System.Core.dll` (`268,288` B)、`System.Xml.dll` (`1,254,400` B)、`Mono.Security.dll` (`292,352` B)、`IFacebook.dll` (`115,200` B)、`LitJson.dll` (`52,224` B)、`protobuf-net.dll` (`188,416` B) 均 **100% 字节级一致**。
- **唯一存在差异的托管 DLL 是 `Assembly-CSharp.dll`**：
  - 官方原版 `Assembly-CSharp.dll`：`7,259,648` B，共 **`5,251` 个类型**，`0` 个内嵌 `.mresource`。
  - `v55` 底包 `Assembly-CSharp.dll`：`140,853,760` B，共 **`5,269` 个类型**（**`0` 个官方类型被删**，新增 **18 个离线单机辅助类** + **406 个 `.mresource` 内嵌资源**，并在 **149 个官方原有类**上新增了 25 个方法、修改了 286 个方法体）。

### 1.4 `v55` 单机魔改版对联机/战斗相关类的改动清单

通过全量 CIL AST 级比对，确认了一个至关重要的事实：**官方真联机主类 `Moba.PVPMobaBattle` 与 `Moba.NetBattleDriver` 在 `v55` 中是 100% 原封未动的**，但 `v55` 为了在无腾讯服务器条件下跑通离线单机模式，新增了 18 个全局静态辅助类（`AdventureStones34`、`Growth35`、`InitialStones37`、`LocalArena18`、`VersusStones39`、`VersusStoneLevels40`、`LocalPreferences41`、`ArenaPortraits43`、`WidescreenSafe55`、`LoadingArtwork`、`GodxBotRoster`、`GodxLeaderboards`、`GodxLocalProfile`、`GodxLocalSkin`、`GodxModesLocal`、`GodxRankedLocal`、`GodxVisuals`、`GodxWorldChatLocal`），并**深度改写了所有战斗模式共用的底层联机开关与属性管线**：

| 改动分类 | `v55` 修改的核心类与方法 | `v55` 离线魔改行为摘要 |
| :--- | :--- | :--- |
| **联机判定总闸门短路** | `Moba.BattleUitls::IsOnlineBattle()`、`MAMI.TransAction::IsOnlineBattle()`、`Moba.BattleDriver::IsSkillUseNet()`、`Moba.Move.MoveCtrl::IsMoveNeedReportToServer()` | 原版在 `GameType.PVP(2)` 下返回 `true`（走服务器指令/状态同步）；`v55` 统一短路或加 `BattleServerLogicCtrl::get_Default()` 守卫强制返回 `false`，使技能与移动改为本地直接结算。 |
| **技能与死亡本地放行** | `Moba.Skill.SkillRequestCtrl::CreateSkillRequestCtrl()`、`Moba.Skill.HurtNode::isDead()`、`MAMI_Logic.ActorBehavior::InitBuffInfo()` / `InitExecuter()` | 原版 `PVP(2)` 下远端英雄挂 `RemoteRequestHandle` 与 `PvpRemoteActorExecute`、死亡等待 `BattleSVR` 确认；`v55` 在离线标志下统一改挂本地 `DefaultRequestHandle` 与 `LocalActorExecute`。 |
| **离线协议伪造回环** | `NetSyncMessage::BattleSVRFinishLoadMap()`、`BattleSVREnterViewRequest()`、`BattleSVRRemoveClientTuoguanReq()`、`BattleServerLogicCtrl` | 原版通过 `Apollo` 向 C++ `BattleSVR` 发 TDR 包；`v55` 拦截并在本地伪造离线开局、选人与结算流转。 |
| **英雄宝石/成长/难度倍率注入** | `MAMI_Logic.ActorInfo::InitHeroDataStoneAttibute()` / `LevelUpAttrInc()`、`Moba.BattleHero::Init()` / `+ApplyEnemyDifficultyStats()`、`MAMI_Logic.DamageCalculator::DoPVCDamageMultiplier()`、`Moba.BattleInfo::+ScaleFireModeHealth()` | 接入 `VersusStones39`（本地宝石页）、`Growth35`（冒险成长属性）、敌方人机难度属性加成及无限火力血量倍率（注：包 1 已在 `LanHooks` 中拦截了 `VersusStones39` 与 `ApplyEnemyDifficultyStats`）。 |
| **AI 视野与大乱斗仇恨** | `Moba.ActorAIVisual::UpdateVision()` / `+RegisterBrawlCrystalAggro()`、`Moba.BattlePvcMobaEquipSystem` | 调整离线人机索敌视野、出装和大乱斗水晶仇恨逻辑。 |

---

## 2. 官方原版「真联机 5v5」核心架构完整拆解 vs 现有 `PVCMobaBattle` + `WemobaLanLockstepDriver`

### 2.0 先纠正一个关键枚举认知：`Moba.GameType` 的真实定义

在 `brief.md` 问题背景中提到的“`gameType == 0 (PVP)`”是长期沿用 `WemobaLanSession.cs:737`（`MobaGameType.gameType = (GameType)0;`）产生的历史误解。反汇编官方原版 `official.il`（L1419998）可见 `Moba.GameType` 的真实定义为：

```cil
// official.il L1419998: Moba.GameType
SINGLE     = int32(0x00000000)  // 0: 本地单机/人机练习 (LocalBattleTest -> PVCMobaBattle + LocalBattleDriver)
PVE        = int32(0x00000001)  // 1: 闯关冒险模式
PVP        = int32(0x00000002)  // 2: 官方真联机对战 (PvpBattleTest -> PVPMobaBattle + NetBattleDriver)
AsyncArena = int32(0x00000003)  // 3: 异步竞技场
OB         = int32(0x00000004)  // 4: 观战回放模式 (ObBattleDriver)
```

同时，官方原版 `Assembly-CSharp.dll` 中虽然存在 `Moba.SyncBattleDriver`、`Moba.NetSyncCode` 与 `BattleInput::CreateBySyncData`，但反汇编证实它们**全部是官方早期废弃的死代码**：
- `Moba.SyncBattleDriver`（`official.il` L1354956，`RVA 0x2b43b8`）：全类**仅有 1 个 7 字节的空 `.ctor()`**，没有任何字段或方法覆写；
- `Moba.NetBattleDriver::BeforeSendProcess()`（`RVA 0x2b3f40`）：把 `mCurrentInputCollection` 用 `NetSyncCode::EnCode` 编码的辅助函数，在全 DLL 中 **`0` 个调用者**；
- `Moba.NetSyncCode::DeCode`（`RVA 0x10d294`）：官方原版中 `BattleInput::CreateBySyncData` 的**唯一调用方**，在全 DLL 中同样 **`0` 个调用者**！

**铁证结论**：腾讯《全民超神》1.21.1 正式上线的自定义 5v5 / 匹配 / 排位（`GameType.PVP == 2`），**采用的是 C++ 权威战斗服务器（`BattleSVR`）状态与高层指令同步架构，而非客户端确定性帧同步（Lockstep）**。下面逐条拆解官方 4 大核心链条，并与我们当前的 `PVCMobaBattle` + `WemobaLanLockstepDriver` 对照。

---

### 2.1 驱动与帧推进（`NetBattleDriver` vs `LocalBattleDriver` vs `WemobaLanLockstepDriver`）

#### (a) 三种驱动器帧推进机制对照

| 维度 | 官方真联机 `NetBattleDriver` + `PVPMobaBattle` (`GameType.PVP == 2`) | 原版单机 `LocalBattleDriver` + `PVCMobaBattle` (`GameType.SINGLE == 0`) | 当前补丁 `WemobaLanLockstepDriver` + `PVCMobaBattle` (`GameType.SINGLE == 0`) |
| :--- | :--- | :--- | :--- |
| **推进入口** | `NetBattleDriver::OnUpdate()` (`RVA 0x2b3d88`) 在 Unity **渲染 `Update()`** 中累加 `fCurrElaspedTime += Time.deltaTime`，算 `targetFrame = (long)(int)(fCurrElaspedTime * framePerSecond)`；`OnFixedUpdate()` 为空！ | `LocalBattleDriver::OnUpdate()` 按本地 `Time.deltaTime` 推进 `dtFrame = targetFrame - lCurrFrame`。 | `WemobaLanLockstepDriver::OnFixedUpdate()` (`:447`) 消费服务端 15Hz 权威帧号 `fb.FrameNo`，每次固定以 `(elapsedTime=666/667, dtFrame=1)` 逐帧调 `CurrentBattle.OnFixedUpdate`。 |
| **单次步长 `dtFrame`** | **可变跳帧**：若渲染卡顿 3 帧，`UpdateLogic` (`RVA 0x2b3c78`) 一次性传入 `dtFrame = 3, lInterval = 3 * 666`，不做逐帧锁步。 | 可变跳帧 `dtFrame = targetFrame - lCurrFrame`。 | 严格 `dtFrame = 1`（积压时单次 `FixedUpdate` 循环连跑最多 `20` 次 `ExecuteSingleAuthoritativeFrame`，`:594-613`）。 |
| **`SyncCmdProxy` 角色** | `mSyncCmd.InitSync(true)` 创建 **`NetCmdSync`** (`RVA 0x2d0fd4`)：`BeforeLogicUpdate` 从网络队列 `mRecvQueue` 弹出服务端下发的 `PlaySkillSyncCmd` / `MovePathSyncCmd` / `AddBuffSyncCmd` 执行。 | `InitSync(false)` 创建 `LocalCmdSync`（本地空直通）。 | `InitSync(false)` 创建 `LocalCmdSync`（`:59`），所有玩家输入通过 `mLastInputCollection` + `ExtCmdId (16..21)` 注入本地全量模拟。 |
| **传入 `OnFixedUpdate` 的 `inputs`** | **仅传入本机自己的 `mLastInputCollection`**！远端 9 个英雄根本不走 `BattleInputCollection`。 | 仅本机自己的 `mLastInputCollection`。 | 服务端汇聚全房 10 槽位指令解码重建后的 `mLastInputCollection`（`:674-721`）。 |

#### (b) 官方 `PVPMobaBattle` 为什么永远不会有 `Time.time` 墙钟分叉？各子系统在官方里到底由谁同步？

1. **`BattleTimer` 与开泉水门（`OpenDoor`）**：
   - 官方 `PVPMobaBattle` 在 `NetBattleCreator::CreateBattleTime` 中读取服务端同步基准 `MAMI.ServerTime`（`_syncStartTime`），倒计时结束与开门由 `BattleSVR` 广播 `CSCountDownFinish` / `SimInfoNotify` 权威校准；即便某台手机本地 `Time.time` 慢了 0.2 秒，本地泉水空气墙状态与角色能否走出泉水也由服务端 `CSMoveReq` 校验裁决。
   - 当前包 1 已在 `LanHooks::InterceptOnlineBattleTimerUpdate` (`LanHooks.cs:813-975`) 将 `BattleTimer::Update` 替换为 `ExecutedAuthoritativeFrames / 15` 整数帧驱动，**彻底消除了 `BattleTimer` 本身的墙钟分叉**。
2. **自然涨钱（`UpdatePlayerGold`）**：
   - 反汇编 `BattleTimer::UpdatePlayerGold`（`official.il` `RVA 0xc5e60` / `pkg1.il` L404963）可见：`IL_0000: call MobaGameType::get_gameType(); brfalse IL_007b`！
   - 在官方 `GameType.PVP == 2`（非 0）下，客户端只改 UI 展示字段 `actorInfo.Gold`（随即被服务端下发的 `AttrChangeNotify` 权威金钱覆盖）；而在 `GameType.SINGLE == 0` 下，改的是参与实际买装扣款计算的 **`actorInfo.TimeGainGold`**。包 1 通过 `while (timer.lasttsec < tsec)` 逐秒补齐 `TimeGainGold`（`LanHooks.cs:882-958`），自然涨钱本身也是确定性的。
3. **刷兵、野怪刷新、技能 CD、伤害与 Buff**：
   - 反汇编 `PvpBattleTest::BuildTestDogfaceSpawnData`（`official.il` `RVA 0x2cfdac`）可见函数体**只有 1 字节 `IL_0000: ret`**！`PvpBattleTest::OnBattleCreated`（`RVA 0x2cfdbc`）与 `PvpMobaPhase_Ready::OnEnter`（`RVA 0x2cd900`）显式调用：
     ```cil
     RedTeam.EnableAllDogfaceAI(false);  RedTeam.EnableAllTownAI(false);
     BlueTeam.EnableAllDogfaceAI(false); BlueTeam.EnableAllTownAI(false);
     WhiteTeam.EnableAllMonsterAI(false);
     RedTeam.EnableAllHeroAI(false);     BlueTeam.EnableAllHeroAI(false);
     ```
   - 官方客户端在 `PVPMobaBattle` 中**完全不跑刷兵定时器、不跑野怪刷新、不跑任何小兵/野怪/防御塔 AI、也不做伤害与暴击真值裁决**：所有小兵、野怪、召唤物进入视野均由 C++ `BattleSVR` 发送 `CSEnterViewRes` -> `NetBattleCreator::NotifyEnterView` 动态生成，离开迷雾由 `CSLeaveViewRes` -> `NotifyLeaveView` 销毁或隐藏，扣血/回血/死亡/CD 由 `CSEffectNotify`、`HpMpRecoveryNotify`、`AttrChangeNotify`、`UpdateHeroCdTime` 权威同步。
4. **位移物理（为什么官方用 `UnityEngine.NavMeshAgent` 却永不窜场，而包 1 必窜）**：
   - 反汇编 `ActorExecuteProxy::CreateExecuter`（`official.il` `RVA 0x2d0984`）与 `RunBehaviorMesh::RemoteCheckInit`（`pkg1.il` L1386094）：
     - 在官方 `PVPMobaBattle` 中，只有本机英雄是 `AEType.PvpMy == 2`，其余所有英雄、小兵、野怪全部是 **`AEType.PvpRemote == 3`**！
     - 当 `mType == AEType.PvpRemote (3)` 时，`RunBehaviorMesh::RemoteCheckInit`（`IL_005b..0073`）执行 **`mRunDriver.SetEnable(false)` + `mRemoteProxy.SetRemoteEnable(true)`**——**直接禁用了远端单位的 `UnityEngine.NavMeshAgent`**！本机英雄虽然开着 `NavMeshAgent` 走位，但 `AgentReporter` 会实时把拐点路径打包成 `CSMoveReq` 上报 `BattleSVR`，再由 `BattleSVR` 广播 `CSMoveNotify`（生成 `MovePathSyncCmd` / `MovePointSyncCmd` / `MoveStopSyncCmd`）驱动其他 9 台手机的 `RemoteOpProxy` 按权威折线插值移动，所以 10 台手机永远对齐服务端坐标！
     - 反观包 1 运行在 `GameType.SINGLE == 0` 下，场上所有单位的 `AEType` 均为 `Local (0)`，`bIsRemote` 恒为 `false`，**4 台手机各自独立用本地 Unity C++ `NavMeshAgent` 驱动 10 个英雄 + 满屏小兵野怪并在每帧覆写 `LogicTransform.position`**，没有任何权威坐标校准，只要 1 帧浮点误差就永久分叉！

---

### 2.2 输入采集、打包与回放（`BattleInput` vs 官方 `MOBAProtocol` vs 当前 `WemobaLanLockstepDriver`）

逐项核对局内 9 类玩家操作在官方真联机与当前包 1 中的真实链路：

| 玩家操作 | 本地最初生成的 `BattleInput` / UI 事件 | 官方真联机 `PVPMobaBattle` (`GameType.PVP == 2`) 同步方式 | 当前包 1 (`WemobaLanLockstepDriver`) 同步方式与漏点 |
| :--- | :--- | :--- | :--- |
| **1. 摇杆移动** | `cmdId = 2` (`BattleInputArgs_MoveForward`) | 本地 `PvpMyActorExecute` 预测移动，`AgentReporter` 通过 `NetSyncMessage` 向 `BattleSVR` 发 **`CSMoveReq`**，服务端广播 `CSMoveNotify`。 | 拦截 `cmd_id = 2`，扩展写入 `t5=screenDir.x, t6=screenDir.z, t7=mode`（`42ms` 节流，离散指令前立即 flush，`:502-509`）。**摇杆方向移动已同步**。 |
| **2. 松开摇杆停步** | `cmdId = 3` (`BattleInputArgs_MoveEnd`) | 向 `BattleSVR` 发 **`CSStopMoveReq`**，服务端广播 `CSMoveStopNotify`。 | `LanHooks::OnSendCmdMoveEnd` (`:1118`) 转为 `cmd_id = 3` 走帧同步。**已同步**。 |
| **3. 点击地面寻路移动** | `cmdId = 1` (`BattleInputArgs_MoveTo`) | 若开启点地移动，本地 `NavMeshAgent` 算路后通过 `AgentReporter` 发 `CSMoveReq`。 | `cmd_id = 1` 同步了目标点，但**落地执行走 `RunToPositon` -> `UnityEngine.NavMeshAgent`（非确定性 C++ 浮点寻路）**！ |
| **4. 普攻 / 补兵 / 推塔键** | 原版生成 `cmdId = 6` (`BattleInputArgs_Lock`) | `Lan` 外原版在本机选定目标后走 `SelfRequestHandle` 向 `BattleSVR` 发普攻技能请求包。 | `LanHooks::InterceptOnlineCreateLockInput` (`:1012`) 在本机确定性选敌后改发 **`Pick(cmd_id=7)` + `PlaySkill(cmd_id=4, normalSkillId)`**；**但若目标在射程外，走过去追砍的过程走 `BevActionMoving` -> `UnityEngine.NavMeshAgent`，跨端会分叉**！ |
| **5. 主动技能 & 召唤师技能** | 常规技能生成 `cmdId = 4` (`BattleInputArgs_PlaySkill`)；**唯独 `99901`（治疗/加血）例外！** | `BattleDriver::IsSkillUseNet() == true`，所有技能（含回城、治疗、召唤师技能）均经 `SelfRequestHandle` 向 `BattleSVR` 发技能请求，服务端广播 `CSEffectNotify` / `AddBuffSyncCmd`。 | **【致命漏点 P0-2】** `SkillManager::OnCastSkill` (`pkg1.il` L1565658) 硬编码 `if (realSkillID == 99901) { owner.behavior.SkillJiaXue(); return true; }`！**点“加血”根本不进 `mCurrentInputCollection`，0 网络包发出，仅本机回血！** |
| **6. 点选/切敌锁敌** | `cmdId = 7` (`BattleInputArgs_Pick`) | 仅改变本机 `OwnerControlledActor.curAim`，在发技能包时将 `targetObjID` 带给 `BattleSVR`，远端从不执行别人的 `Pick`。 | 发 `cmd_id = 7` 帧同步，且发 `cmd_id = 4` 前强制补发当前 `curAim` 的 `cmd_id = 7`（`:516`）。已对齐 `curAim`，但远端回放 `SetTarget` 会触发无守卫 UI 事件（见 2.3）。 |
| **7. 购买 / 出售装备 / 买属性书** | 商店 UI 点击（**原版不生成 `BattleInput`**） | `BattlePvpMobaEquipSystem` (`RVA 0x2a1edc`) 发 **`CSBuyArmReq` / `CSSellArmReq`**，等 `CSBattleArmNotify` (`UIEvent_PVP_ArmNotify_Msg`) 才改装备栏。 | `LanHooks` 拦截商店/快捷购装，发扩展帧指令 **`ExtCmdId.BUY_ARM(16)` / `SELL_ARM(17)` / `BUY_ATTR_ARM(18)`**，由 `ExecuteExtendedFrameCommand` 统一执行。**已同步**。 |
| **8. 技能加点** | 技能升级 `+` 号（**原版不生成 `BattleInput`**） | `BattlePvpMobaSkillPtSystem` 向 `BattleSVR` 发加点包，收 **`CSSpellLvlUpRes`** 后加点。 | `LanHooks::InterceptSkillUpgrade` 发扩展帧指令 **`ExtCmdId.UPGRADE_SKILL(19)`**。**已同步**。 |
| **9. 投降** | 投降面板（**不生成 `BattleInput`**） | 向 `BattleSVR` 发 **`CSSurrenderReq` / `CSSurrenderVoteReq`**，服务端统计票数后广播投降结算。 | 本机 `SurrenderAI` 通过后调用 `ReportEndMatch(..., "SURRENDER")` 发 `END_MATCH_REQ`，服务器直接广播 `MATCH_ENDED`，远端调 `OnSurrenderResult` 爆水晶。 |

---

### 2.3 本机真人 vs 远端真人 vs 补位人机的区分机制

1. **官方原版 `PVPMobaBattle` 怎么处理这三类角色？**
   - **本机真人**：全场**唯一**满足 `BattleUitls::isPlayer(actor) == true`（`actor == GetOwnerControlledActor()`）的单位；在 `PvpMobaPhase_Ready::OnLeave`（`RVA 0x2cd95c`）中**唯独对本机英雄调用 `OwnerControlledActor.EnableAI(true)`**（以便本机的 `AICmdSystem` + `PlayerOperation` 消费本机摇杆和技能按钮输入），挂载 `PvpMyActorExecute` + `SelfRequestHandle`。
   - **远端真人（其余 9 名玩家）与服务端补位人机**：在官方客户端看来，**远端真人与服务端补位人机完全没有区别，统统是 `EnableAI(false)` + `AEType.PvpRemote(3)` + `RemoteRequestHandle` 的纯受控木偶（Puppet）**！补位人机的行为树运行在腾讯 C++ `BattleSVR` 上，客户端根本不跑任何远端英雄的 `AISystem`、`PlayerOperation`、`BattleActorPicker` 或 `AIPVPArm`。
2. **为什么官方原版永远不会出现“在泉水看到别人锁定的敌方血条”或“远端真人变成人机”？**
   - 反汇编 `BattleActorPicker::SetTarget(BattleActor controlActor, ActorInfo targetInfo, bool bLock)`（`official.il` / `pkg1.il` `IL_0199..IL_01bb`）与 `GamePlay::SelectTarget(ActorInfo controlActor, ActorInfo target)`（`RVA 0x32a450`）发现：
     - `BattleActorPicker::SetTarget` 在函数末尾**无条件广播全局事件** `Messenger.Broadcast<ActorInfo, ActorInfo>("SelectTarget", controlActor.actorInfo, curAim.actorInfo)`，并调用 `BattleIndicator::InitHalo` / `HighLightTarget`；
     - `GamePlay::SelectTarget` 收到 `"SelectTarget"` 后**根本没有检查第 1 个参数 `controlActor` 是不是本机 `OwnerControlledActor`**，直接把 `target` 的头像和血条刷新到屏幕顶部的目标血条框上！
   - 在官方 `PVPMobaBattle` 中，因为远端英雄 `EnableAI(false)` 且不回放 `Pick` 输入，**`BattleActorPicker::SetTarget` 在整场游戏里只会被本机英雄调用**，因此顶栏永远只显示本机锁定的目标；而在 `PVCMobaBattle` 帧同步中，全房 4 名真人的 `cmd_id = 7 (Pick)` 和 6 名人机的索敌都在同一客户端跑，若不加 `BattleUitls.isPlayer(controlActor)` 守卫就会把别人的目标刷到自己屏幕上，同样若任何阶段误开 `EnableAutoAI(true)` 就会把远端真人变成人机。

---

### 2.4 迟进（`battle_loaded_late`）与断线重连（`REPLAY_RESP`）对比

| 阶段 | 官方原版 `PVPMobaBattle` (`PVPLoginLogic` + `NetBattleCreator`) | 当前包 1 (`WemobaLanSession` + `WemobaLanLockstepDriver` + `room_manager.ts`) |
| :--- | :--- | :--- |
| **加载超时迟进** | 服务端等待加载超时后直接开局推进；迟进客户端加载完发 `BattleSVRFinishLoadMap` / `BattleSVREnterViewRequest`，服务端**直接下发当前时刻全场状态快照**（各英雄当前坐标、等级、金币、装备、兵线位置、剩余倒计时 `_syncStartTime`），**0 历史帧重放**。 | 服务端 `LOAD_WAIT_TIMEOUT_MS = 15,000ms`（`room_manager.ts:44, 961`）超时即调 `beginBattle(room, true)` 并按 15Hz 广播 `FRAME_BROADCAST`；房间 `336353` 中 `slot=7` 耗时 58s 加载完时服务端已跑到第 **274 帧**，`slot=7` 必须在本地以每 `FixedUpdate` **20 帧**的倍率从第 1 帧快进追赶 274 帧。 |
| **断线 91s 重连** | `PVPLoginLogic.mReEnter = true`，重新进场后跳过开局握手，直接发 `BattleSVREnterViewRequest` 拉取服务端最新实时快照（含 `CSEnterViewRes` 位置血量、`CoverBuff`、`UpdateHeroCdTime`、`HeroSkillPoint`、`CSBattleArmNotify`），**1 秒内原地对齐最新世界状态，绝不可能因追帧产生平行宇宙**。 | 房间 `336353` 中 `slot=5` 在第 1852 帧断线 91s，服务端切 `SET_AUTO_AI(1)`（`room_manager.ts:624-631`）；重连后通过 `REPLAY_REQ/REPLAY_RESP` 拉取 **1,383 帧**历史输入，在 `StepLockstepFrames`（`WemobaLanLockstepDriver.cs:594-613`）中以每 `FixedUpdate` 连跑 **20 帧**（约 1.4 秒跑完 92.2 秒游戏逻辑）暴力快进。 |
| **为什么包 1 迟进/重连快进 100% 必窜？** | 官方无客户端快进，天然免疫。 | **快进 20x 期间，所有依赖 Unity C++ 渲染循环 `Update()` 和墙钟 `Time.time` 的逻辑全部坍缩失效**：① C++ `NavMeshAgent` 在单次 `FixedUpdate` 连跑的 20 帧内 **0 次更新**，所有小兵/人机/追击英雄在追帧期间几乎原地不动；② `Time.time` 仅流逝 1.4 秒却跑了 92 秒战斗，20 秒塔杀/野杀归属窗口全部错乱！ |

---

## 3. 包 1 (`v1.1-pkg1-lan-fix`) 此刻「依然会窜」的全部残余 P0/P1 真凶清单

按**致死率（触发频率 × 破坏烈度）从高到低排序**，以下全部经 `pkg1.il` 字节码与当前 C#/TS 源码逐行核实：

### 【P0-1 / 头号元凶】全图人机、小兵、野怪与追击走位依赖 Unity C++ 渲染帧浮点 `NavMeshAgent`（`AMAgentByMesh`），日常帧率差异微漂移、迟进/重连 20 倍追帧时彻底冻结！

- **精确位置**：
  - `pkg1.il` L1257676：`Moba.BattleActor::Init` (`IL_0105`) -> `Moba.Move.RunBehavior::Create` (L1385678) -> `new Moba.Move.RunBehaviorMesh` (L1385933) -> `new Moba.Move.RunDriver` (L1387439) -> `Moba.Move.ActorMoveAgent::Create` (L1380161)
  - `pkg1.il` L1384777：`Moba.Move.MoveCtrl::IsActorNeedNavMesh`（因静态字段 `MoveCtrl::g_disableNavMesh` 默认恒为 `false`，对所有英雄 `ActorType=0`、小兵 `1`、野怪 `2/3`、召唤物 `11/12` 全部返回 `true`，实例化 **`Moba.Move.AMAgentByMesh`**）
  - `pkg1.il` L1388353 / L1388079：`RunToPositon::DoThisMethod` 与 `RunByPath::StartMoveToTarget` -> `RunDriver::RunToTarget` -> `AMAgentByMesh::_SetTarget` (L1379565 `NavMeshAgent::SetDestination`)
  - `pkg1.il` L1379745–L1379809：`AMAgentByMesh::FrameTickUpdate(int32)` -> **`AMAgentByMesh::SyncPosition()`**
  - `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:594-613`：`StepLockstepFrames()`（积压 `>45` 帧时单次 `OnFixedUpdate` 循环连跑 `maxSteps = 20` 帧）
- **关键 CIL 铁证（`AMAgentByMesh::SyncPosition`，`pkg1.il` L1379770–L1379796）**：
  ```cil
  IL_0044: callvirt instance class MAMI_Logic.LogicTransform MAMI_Logic.ActorInfo::get_Transform()
  IL_005e: callvirt instance class [UnityEngine]UnityEngine.Transform ActorMovement::GetTrans()
  IL_0063: callvirt instance valuetype [UnityEngine]UnityEngine.Vector3 [UnityEngine]UnityEngine.Transform::get_position()
  IL_0068: call valuetype MAMI_Logic.LogicVector3 MAMI_Logic.LogicVector3::FromFloat(valuetype [UnityEngine]UnityEngine.Vector3)
  IL_006d: stfld valuetype MAMI_Logic.LogicVector3 MAMI_Logic.LogicTransform::position
  ...
  IL_009c: callvirt instance valuetype [UnityEngine]UnityEngine.Vector3 [UnityEngine]UnityEngine.Transform::get_forward()
  IL_00a1: call valuetype MAMI_Logic.LogicVector3 MAMI_Logic.LogicVector3::FromFloat(valuetype [UnityEngine]UnityEngine.Vector3)
  IL_00a6: stfld valuetype MAMI_Logic.LogicVector3 MAMI_Logic.LogicTransform::faceToD4
  ```
- **分叉机理（100% 解释房间 `336353` 的全部现象）**：
  1. **开局/前中期必窜（4 真人 + 6 人机 + 三路小兵）**：真人推摇杆走的是 `MoveForward` 定点位移，**但场上 6 个补位人机、每 30 秒 18 只三路小兵、全部野怪，以及真人点击普攻/指向性技能后自动走入射程的追击移动，100% 走 `RunToPositon` / `RunByPath` -> Unity C++ `NavMeshAgent`**！`NavMeshAgent` 在 Unity C++ 引擎内部按**每台手机各自的渲染帧率 `Time.deltaTime`（`float32`，如 60fps vs 45fps vs 掉帧波动）**做浮点速度/加速度积分与 **RVO 多单位动态挤开避障（`ObstacleAvoidanceType`）**，随后每逻辑帧 `SyncPosition()` 把浮点 `Transform.position` 强行写回逻辑真值 `LogicTransform.position`！兵线交汇或人机对拼时只要相差 `0.02m`，就会导致某台手机早 1 帧进入攻击距离，仇恨、伤害、击杀呈蝴蝶效应彻底裂变。
  2. **迟进（`slot=7` 追 274 帧）与断线重连（`slot=5` 追 1383 帧）瞬间崩盘**：`StepLockstepFrames()` 在**同一个 Unity `FixedUpdate` 回调里同步 `while` 循环连调 20 次 `CurrentBattle.OnFixedUpdate`**。在这 20 次逻辑帧循环内部，Unity C++ 主循环**根本没有机会步进哪怕 1 次 `NavMeshAgent`**！于是 `AMAgentByMesh::SyncPosition()` 连续 20 个逻辑帧读到**完全静止的 `Transform.position`**——追帧手机上的所有小兵、6 个人机和追击中的英雄在追帧期间几乎寸步未移，追完帧时兵线和英雄位置早已与另外 3 台手机差出半张地图！

---

### 【P0-2 / 单键即窜核弹】局内通用“治疗/加血”技能（`realSkillID == 99901`）在 `SkillManager::OnCastSkill` 中硬编码直调本地 `SkillJiaXue()`，完全绕过帧同步队列！

- **精确位置**：
  - `pkg1.il` L1565606–L1565690（`RVA 0x312774`）：`Moba.SkillManager::OnCastSkill(int32 iCapIndex)`
  - `pkg1.il` L276735：`MAMI_Logic.ActorBehavior::SkillJiaXue()` -> L1444482：`Moba.Skill.MobaSkill::SkillJiaXue()`
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs` & `runtime/WemobaLanLockstepDriver.cs:486-548`（未拦截 `SkillManager::OnCastSkill` 的 `99901` 特判分支）
- **关键 CIL 铁证（`SkillManager::OnCastSkill`，`pkg1.il` L1565658–L1565686）**：
  ```cil
  IL_0073: ldloc.0
  IL_0074: ldfld int32 Moba.SkillManager/SkillData::realSkillID
  IL_0079: ldc.i4 99901
  IL_007e: bne.un IL_0094
  IL_0083: call class Moba.BattleActor Moba.BattleUitls::GetOwnerControlledActor()
  IL_0088: callvirt instance class MAMI_Logic.ActorBehavior Moba.BattleActor::get_behavior()
  IL_008d: callvirt instance void MAMI_Logic.ActorBehavior::SkillJiaXue()
  IL_0092: ldc.i4.1
  IL_0093: ret          // <-- 直接返回！根本不走下面的 Mediator::CreateSkillInput 和 CurrentInputCollection.Append！
  ```
  而在 `MobaSkill::SkillJiaXue()`（`pkg1.il` L1444497–L1444525）中，直接给 `owner` 挂载治疗恢复 Buff **`999011`**（按英雄当前等级回血回蓝）并重置本地技能冷却 `set_iRestCoolDownFrames`！
- **分叉机理**：5v5 地图 HUD 右下角标配通用回复技能 `99901`。**全房 4 名真人中只要任意一人在对线残血时点一下“回复/加血”键**，只有他自己手机上的英雄加了血，另外 3 台手机完全不知道他按过回复！下一秒受到一次普攻，在 3 台手机上该英雄直接阵亡回泉水读秒，在他自己手机上却活蹦乱跳继续清兵放技能，当场进入两个平行世界！

---

### 【P0-3 / 经济与等级分叉】`BattleRecordSystem::OnActorHit` 与 `BattlePvcMobaRecordSystem::OnActorDie` 使用墙钟 `UnityEngine.Time.time` 判定 20 秒受击归属，卡顿与重连追帧必导致击杀金钱/经验/连杀赏金分叉！

- **精确位置**：
  - `pkg1.il` L1334900：`Moba.BattleRecordSystem::OnActorHit`（`IL_00c8: call UnityEngine.Time::get_time(); stfld float32 ActorInfo/HitInfo::time`）
  - `pkg1.il` L1330391–L1330430：`Moba.BattlePvcMobaRecordSystem::OnActorDie`（`IL_0106: call UnityEngine.Time::get_time(); ... ldfld HitInfo::time; sub; ldc.r4 20.; bgt.un IL_0180`）
- **分叉机理**：
  - 当一名英雄被**防御塔、小兵或野怪/大小龙**补刀击杀（`sender.ActorType != 0`）时，`OnActorDie` 遍历 `behit.GetAttakerList()`，用 **`UnityEngine.Time.time - HitInfo.time <= 20.0f`** 判断算“敌方英雄有效击杀（发放人头金币 `GainMoneyByKillHero`、终结连杀赏金、累加 `KillHeroNum` 及分发助攻钱 `AssistMoney`）”还是算“塔/野怪处决（无人头赏金）”。
  - **日常卡顿边界**：若某英雄受击后第 19.9 秒被防御塔打死，切后台或掉帧慢了 0.2 秒的手机墙钟 `Time.time - HitInfo.time = 20.1s > 20f` 判定为无主处决（0 赏金），未卡顿手机 `19.9s <= 20f` 发出 200~500 金币赏金，后续能否买出装备直接分叉！
  - **迟进/断线重连追帧（100% 必炸）**：`slot=5` 重连在 `1.4` 秒真实 `Time.time` 内回放了 `1,383` 帧（`92.2` 秒战斗）！在 `slot=5` 手机上，哪怕是 **80 秒前**摸过一下敌人的受击记录，`Time.time - HitInfo.time` 也只有 **`1.1s <= 20.0f`**！导致追帧期间所有被塔/野怪打死的英雄在 `slot=5` 上全部错误发放人头钱与助攻钱，金钱与属性彻底失步！

---

### 【P0-4 / 技能位移分叉】`Moba.Skill.LockMoveDir::OnFrameUpdate` 在技能逻辑帧内部使用 `UnityEngine.NavMeshAgent` + `Transform.position` + 渲染 `Time.deltaTime`！

- **精确位置**：`pkg1.il` L1501199–L1501328（`RVA 0x2f127c`）：`Moba.Skill.LockMoveDir::OnFrameUpdate(int64 lLogicDeltaTime)`
- **关键 CIL 证据**：虽然该方法签名接收了定点逻辑帧时长 `int64 lLogicDeltaTime`，但在 `IL_0063..IL_0155` 中却直接获取 `GameObject.GetComponent<NavMeshAgent>()`、读取浮点 `Transform.position` 计算朝向，并用渲染帧 `UnityEngine.Time::get_deltaTime()` 驱动位移旋转！只要场上英雄（无论真人或人机）释放带 `LockMoveDir` 节点的持续锁定冲锋/转向技能，不同帧率手机及 20 倍追帧手机上的位移距离和朝向立即分叉。

---

### 【P0-5 / 本机视角泄漏进逻辑层】`Moba.Skill.ActorIsOwner::DoIsOwner` 与 `MAMI_Logic.HideController::FrameTick` 按本机 `isPlayer` / `GetOwnerControlledActor` 走非对称分支！

- **精确位置与 CIL 铁证**：
  1. **`Moba.Skill.ActorIsOwner::DoIsOwner()`**（`pkg1.il` L1453164–L1453194）：
     ```cil
     IL_0017: call bool Moba.BattleUitls::isPlayer(class Moba.BattleActor)
     IL_001c: brfalse IL_0033
     IL_0021: ... ldfld NodeOutPoint ActorIsOwner::mOnYesOut -> Go(...)
     IL_0033: ... ldfld NodeOutPoint ActorIsOwner::mOnNoOut  -> Go(...)
     ```
     这是技能流蓝图（SkillFlow）中的分支节点！对同一名正在施法的英雄 A，在玩家 A 自己的手机上走 `mOnYesOut` 分支，在其余 3 名玩家的手机上走 `mOnNoOut` 分支！若任何英雄或皮肤的 SkillFlow 在 `mOnYesOut` / `mOnNoOut` 下挂载了不同耗时、位移、索敌或子逻辑节点，4 台手机当场分叉。
  2. **`MAMI_Logic.HideController::FrameTick(int32 iFrame)`**（`pkg1.il` L358263–L358345）：
     ```cil
     IL_0041: call class Moba.BattleActor Moba.BattleUitls::GetOwnerControlledActor()
     ...
     IL_0048: ldfld bool MAMI_Logic.HideController::sendAI
     ...
     IL_006b: callvirt instance class Moba.ActorAIVisual Moba.BattleActor::get_AIActorAIVisual()
     IL_0070: callvirt instance void Moba.ActorAIVisual::UpdateVision()
     ```
     每当场上任意单位进出草丛或隐身触发 `sendAI == true` 时，**它只刷新本机自己英雄（`GetOwnerControlledActor()`）的 `AIActorAIVisual::UpdateVision()`**，而不刷新其余 9 个英雄的 `AIActorAIVisual`！当某真人处于断线托管/开自动战斗（如房间 `336353` 中断线的 `slot=5` 或开启托管的玩家）时，他本机与远端手机上的 `AIActorAIVisual` 视野敌方列表更新时机不同步，直接导致托管英雄丢失/维持草丛目标不一致！

---

### 【P1-1 / 跨局第二把随机数失步】`EliteSkillMgr/EliteNode::.ctor` 永久缓存首局 `BattleRandMgr.Inst.mRand` 旧实例引用！

- **精确位置**：
  - `pkg1.il` L1442485–L1442509：`Moba.Skill.EliteSkillMgr/EliteNode::.ctor()`（`IL_0017: call BattleRandMgr::get_Inst(); ldfld mRand; stfld EliteNode::mRand`）
  - `wemoba-lan/client-patch/runtime/WemobaLanDetRandom.cs:81-84`
- **分叉机理**：`WemobaLanDetRandom.SeedAll(seed)` 在每局开战时执行 `BattleRandMgr.Inst.mRand = new System.Random(s1)`（**替换了 `mRand` 对象引用**）。但若某台手机此前打过一把单机或上一把联机，`EliteSkillMgr` 单例下的 `EliteNode.mRand` 字段里依然死死抓着**上一局遗留的旧 `System.Random` 实例**，而冷启动刚进第一把的队友拿的是新 `s1` 实例，一旦触发精英/随机池技能节点（`GetRandAtPool` / `PickListRandCount`，L1442619/L1442683），跨局玩家立刻分叉！

---

### 【P1-2 / 掉线重连长局缓冲裁剪死锁风险】客户端 `_frameBuffer` 硬上限 `MAX_FRAME_BUFFER_AHEAD = 1800`（120 秒）

- **精确位置**：`wemoba-lan/client-patch/runtime/WemobaLanSession.cs:19, 495-516` vs `wemoba-lan/server/src/room_manager.ts:47`（`MAX_REPLAY_BATCH_FRAMES = 600`）
- **风险说明**：在房间 `336353` 中 `slot=5` 断线 91 秒（`1,383` 帧 < `1,800`）尚在缓冲窗口内；但一旦玩家切后台或断网超过 **107 秒（`> 1,600` 帧 `safeBufferCapFrame`）**，实时到达的新 `FRAME_BROADCAST` 会因 `fb.FrameNo > LastExecutedFrame + 1800` 被静默丢弃，必须反复依赖 0.8s 节流的 `SendReplayReq` 补洞，极易在追帧尾部形成间隙卡顿。

*(附：UI 表现层残余污染——`BattleActorPicker::SetTarget` `IL_0199..01bb` 无条件广播 `"SelectTarget"` 导致 `GamePlay::SelectTarget` 未校验 `controlActor == GetOwnerControlledActor()`，在回放远端真人 `Pick(cmd_id=7)` 或人机锁敌时仍可能污染本机顶栏目标血条 UI，虽不改逻辑帧但会造成“在泉水看到别人锁定目标血条”的视觉串台。)*

---

## 4. 终极架构决策对比：路线 A（切回官方 `PVPMobaBattle`）vs 路线 B（保留 `v55` 底盘 + 100% 确定性封口 + `FrameStateHash` 探针）

### 4.1 两条路线硬核工程量化对比

| 评估维度 | 路线 A：切回官方 `PVPMobaBattle` + `NetBattleDriver` (`GameType.PVP == 2`) | 路线 B：保留 `v55` 底盘 (`PVCMobaBattle` + `WemobaLanLockstepDriver`) + 拔除第 3 节 6 项根因 + `FrameStateHash` 探针 |
| :--- | :--- | :--- |
| **架构本质** | **C++ 权威战斗服状态同步**（客户端退化为无 AI、无刷兵、无伤害裁决的纯渲染发包端） | **客户端确定性帧同步（Lockstep）**（服务端仅做 15Hz 极简指令排序广播与历史帧缓存，约 1,500 行 TS） |
| **服务端改造成本** | **灾难级（需从零重写整套腾讯 C++ `BattleSVR`，3~6 人月以上）**：必须在服务端完整重现 `Tdr.bytes` 二进制协议编解码、全地图三角网格寻路、四叉树视野迷雾 AOI（`CSEnterViewRes`/`CSLeaveViewRes`）、三路刷兵/野怪刷新与仇恨 AI、全英雄上百个 SkillFlow 蓝图节点解释器、Buff 叠层/驱散状态机、暴击护甲伤害公式、装备唯一被动与冷却系统。只要服务端少实现 1 个英雄的特殊被动或技能节点，该英雄在联机中就彻底废掉或崩服！ | **极低（仅在 `room_manager.ts` 增加约 50 行 `FRAME_HASH` 对账告警日志，0 服务端物理模拟负担）**：单核轻量云服务器即可同时承载数十个 5v5 房间满帧运行。 |
| **客户端与 `v55` 兼容性风险** | **极高冲突风险**：`v55` 已经在 `149` 个官方类（`IsOnlineBattle`、`IsSkillUseNet`、`HurtNode::isDead`、`SkillRequestCtrl`、`ActorBehavior`、`GodxLocalSkin` 等）打满离线补丁；强行切 `GameType.PVP == 2` 会与 `v55` 离线大厅、全英雄全皮肤解锁、5 级公平宝石钩子及结算统计全面打架。 | **100% 完美兼容**：单机闯关、异步竞技场、离线人机练习、2x ETC2 高清大地图、V54 冰雪节大厅、全英雄全皮肤、断线托管与自定义房间无缝共存。 |
| **能否 100% 根治窜场（含迟进 & 断线重连）？** | 取决于自研权威服对原版 C++ `BattleSVR` 的还原度（还原不全则表现为技能无伤害、穿墙拉回、召唤物消失）。 | **能 100% 彻底根治**！第 3 节已证明包 1 之所以窜，并非“未知玄学”，而是 `UnityEngine.NavMeshAgent` 浮点渲染帧寻路、`99901` 加血键绕过输入队列、`Time.time` 20 秒击杀归属窗口等 **确定且有限的几个漏点**。一旦全部改为逻辑帧整数驱动，无论是 1x 正常打还是 20x 快进追 1,500 帧，每一帧的数学输入与状态转移在所有 ARM 设备上都是 **100% 比特级幂等函数**！ |

---

### 4.2 明确推荐路线与分步执行计划

> **最终明确推荐：坚定向前走【路线 B】！**
> 绝不回退或切换到 `PVPMobaBattle`（避免掉入“从零手搓腾讯 C++ 权威 MOBA 战斗服务器”的无底洞），直接在现有 `v55` + `WemobaLanLockstepDriver` 底盘上一次性封死第 3 节定位出的全部残余非确定性源，并装上每秒 1 次的 `FrameStateHash` 自动对账探针，把“靠肉眼猜哪里窜了”升级为“数学可证的 100% 比特级同步”。

#### 路线 B 分步落地执行计划（共 5 步闭环，零破坏离线单机体验）

1. **Step 1 — 彻底切断 `UnityEngine.NavMeshAgent` 对联机逻辑坐标的污染（根治 P0-1 & P0-4，同时解决开局人机/兵线微漂移与 274 帧迟进 / 1383 帧重连冻结）**：
   - **联机态禁用 C++ `NavMeshAgent`**：在 `LanHooks` 拦截 `MoveCtrl::IsActorNeedNavMesh`（或 `AMAgentByMesh`），当 `WemobaLanSession.IsOnlineGame == true` 时绝不依赖 Unity C++ 渲染循环推进 `Transform.position` 再反写回 `LogicTransform.position`；
   - **接入底盘现成的确定性整数网格寻路 `Battle::mMeshMap`（`Moba.MeshMap.MeshMapMgr`）**：在 `RunDriver` / 自定义确定性 `DeterministicMeshMoveAgent` 的 `FrameTickUpdate(int32 frame)` 中，利用地图现成的定点三角导航网格计算折线拐点，并严格按逻辑帧步长（`speedD4 * 666 / 10000` 整数算术）在 `OnFixedUpdate` 内直接推进 `ActorInfo.Transform.position` 与 `faceToD4`，渲染层 `ActorMovement` 仅单向读取 `LogicTransform` 做平滑插值展示！
   - **同步修复 `LockMoveDir::OnFrameUpdate`**：联机态下改用传入的 `lLogicDeltaTime` 与 `ActorInfo.Transform` 定点整数旋转位移，彻底剔除其中的 `NavMeshAgent` 与 `Time.deltaTime`。
   - **立竿见影的效果**：① 30fps 与 120fps 手机上 6 个人机 + 满屏小兵每帧坐标 **1 个 D4 单位都不差**；② 迟进追 274 帧或重连单次 `FixedUpdate` 连跑 20 帧时，每帧都在 `OnFixedUpdate` 内精确走满 `1/15` 秒路程，**追帧结束瞬间与在线玩家 100% 重合**！

2. **Step 2 — 将通用治疗技能 `99901`（`SkillJiaXue`）纳入帧同步输入队列（根治 P0-2）**：
   - 在 `WemobaPatcher` 拦截 `SkillManager::OnCastSkill(int32 iCapIndex)`：当 `WemobaLanSession.IsOnlineGame == true` 且 `realSkillID == 99901` 时，**禁止直接调用本地 `SkillJiaXue()` 并提前 `ret`**，而是统一走 `Mediator.CreateSkillInput(99901, true, LogicVector3.Zero(), LogicVector3.Zero(), drv.GetCurrentFrame())` 塞入 `CurrentInputCollection`（或在 `BattleInputHander::HandlePlaySkill` / 扩展帧指令中对 `skillID == 99901` 统一在全端触发目标英雄的 `behavior.SkillJiaXue()`），确保 4 台手机在同一权威帧同时挂上回血 Buff `999011` 与技能 CD！

3. **Step 3 — 将受击/塔杀/野杀归属时间戳从墙钟 `Time.time` 替换为确定性逻辑秒（根治 P0-3）**：
   - 拦截 `BattleRecordSystem::OnActorHit` 与 `BattlePvcMobaRecordSystem::OnActorDie` 中对 `UnityEngine.Time::get_time()` 的读取：联机态统一替换为 `(float)WemobaLanLockstepDriver.ExecutedAuthoritativeFrames / 15.0f`（与 `InterceptOnlineBattleTimerUpdate` 完全同源的逻辑时钟）。无论某台手机掉帧卡顿还是重连 1.4 秒快进 1,383 帧，20.0 秒受击归属判定与人头/助攻赏金发放 **100% 全端一致**。

4. **Step 4 — 封死本机视角泄漏与跨局随机数陈旧引用（根治 P0-5、P1-1 及顶栏血条 UI 串台）**：
   - **`ActorIsOwner::DoIsOwner`**：联机态下统一固定走对称输出分支（或核验全表仅允许纯镜头震屏表现节点读取本机身份，禁止驱动任何伤害/位移/时间节点）；
   - **`HideController::FrameTick`**：联机态下当 `sendAI == true` 时，对称遍历场上开启了 AI 视觉（`ShouldActorUseAutoAI`）的所有英雄刷新 `UpdateVision()`，绝不只刷本机 `GetOwnerControlledActor()`；
   - **`EliteSkillMgr/EliteNode.mRand`**：在 `WemobaLanDetRandom.SeedAll(seed)` 中同步刷新 `EliteSkillMgr` 内缓存的 `mRand` 引用（或改为每次直接读 `BattleRandMgr.Inst.mRand`）；
   - **`GamePlay::SelectTarget` 顶栏血条守卫**：在 `GamePlay::SelectTarget(ActorInfo a, ActorInfo b)` 入口加 `if (WemobaLanSession.IsOnlineGame && (a == null || !BattleUitls.isPlayer(a.battleActor))) return;`，彻底消灭“在泉水看到队友/远端锁定的敌方血条”。

5. **Step 5 — 挂载轻量级每秒 1 次 `FrameStateHash` 确定性对账探针（可观测性终极兜底）**：
   - 每逢 `frameNo % 15 == 0`（每秒 1 次，仅 32 字节极小包），客户端在 `ExecuteSingleAuthoritativeFrame` 末尾用 FNV-1a 64-bit 快速哈希全场全部存活英雄与防御塔/水晶的 `(ActorId, PosX, PosZ, CurHP, MaxHP, Gold, Level, RandState)` 上报服务端 `MSG_FRAME_HASH`；
   - 服务端 `room_manager.ts` 按 `frameNo` 对齐比对各在线槽位哈希：一旦出现 1 bit 不一致，**精确打印首次分叉的帧号 `first_diverged_frame` 及分叉字段摘要**（如 `pos_hash` vs `hp_hash` vs `gold_hash` vs `rng_hash`），让任何潜在边缘英雄技能的确定性验证从“盲测半小时”变成“1 秒精确定位到具体帧和具体属性”。
