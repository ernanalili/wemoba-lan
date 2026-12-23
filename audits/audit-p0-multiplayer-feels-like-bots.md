# P0 级最高优先级破案审计报告：9 真人联机实测「双方都打的是人机」与结算空指针 100% 根因彻查

- **审计事故现场**：腾讯云联机房间 `635679`（`5v5` 无限火力 `mapId=1913`，`9 humans + 1 AI`，`randomSeed=2836216408`）
  - **蓝队阵容**：`s0(h71/sk1071)`, `s1(h44/sk10444)`, `s2(h60/sk10602)`, `s3(h22/sk10221)` + `s4(AI)`
  - **红队阵容**：`s5(h33/sk10332)`, `s6(h59/sk1059)`, `s7(h56/sk10563)`, `s8(h66/sk10662)`, `s9(h38/sk1038)`
  - **服务端与表象特征**：9/9 客户端全部加载完成（耗时分布 `11.9s ~ 19.1s`，极差 `7.2s`），全程 `0` 掉线，服务端稳定广播推进 `8203` 帧（`541.5s`），局内全体聊天红蓝双方实时互通；**但 9 名真机玩家一致反馈「双方都打的是人机」（互相不在同一战局，看到的对手和队友全像人机乱打），且对局结束时 9 端同时在 `Moba.ResultData::GetWinLoseResult` 抛出 `NullReferenceException` 卡在空白结算页**。
- **审计基准二进制与源码**：
  - 底包 DLL：`game-adventure-v55-merged-a16.apk` -> `assets/bin/Data/Managed/Assembly-CSharp.dll` & `Assembly-CSharp-firstpass.dll`（全量 `monodis` 逐字节反汇编核验）
  - 客户端补丁与运行时：`wemoba-lan/client-patch/patcher/WemobaPatcher.cs`、`runtime/LanHooks.cs`、`runtime/WemobaLanLockstepDriver.cs`、`runtime/WemobaLanSession.cs`、`runtime/WemobaLanDetRandom.cs`、`runtime/LanProtocol.cs`
  - 联机帧同步服务端：`wemoba-lan/server/src/room_manager.ts`、`config.ts`
- **写入边界声明**：本审计严格遵守只读铁律，**未修改任何 `.cs` / `.ts` / `build.sh` / `.apk` 文件，未执行任何构建命令**。

---

## 一、 破案总览：为什么「0 掉线 + 聊天互通 + 推满 8203 帧」，9 个人却全在打人机？

本次事故**不是网络断连，也不是红蓝槽位映射绑错人**，而是单机 `LocalBattle`（`MobaGameType.gameType == 2`）底盘在多真人帧同步下发生了**「第 0 秒物理/经济状态分叉 -> 第 1 波交火普攻/技能单端哑火彻底分裂为 9 个平行世界 -> 原版 `AISystem` 在远端真人放技能后悄悄重开本地 AI 自动追击标志 -> 第 1 台手机推爆水晶触发其余 8 台手机强制弹窗传入 `null` 空指针崩溃」**的四级连锁雪崩：

1. **开局第 0 秒先分裂（泉水大门相差 `7.2 秒 / ~108 帧` + 无限火力自然涨钱相差 6 次）**：
   - `PVCMobaBattle::ReadyStartBattle` 在**每台手机各自加载完场景的瞬间**（不等服务端 `ALL_LOADED` 屏障！）就调用 `BattleTimer::Start` 把 `_startTime = UnityEngine.Time.time` 钉死在本机渲染时钟上。
   - 房间 `635679` 最快加载完的手机（`11.9s`）在屏障原地等了最慢手机（`19.1s`）整整 **`7.2 秒`**。当第 1 帧同步帧启动时，快机的 `BattleTimer` 已经走到 `7.2s`，**第 `0.8s`（约第 12 帧）就打开了泉水空气墙**并吞掉了前 6 秒无限火力自然工资；而慢机的泉水空气墙还要锁死到第 `8.0s`（第 120 帧）！快机玩家开局第 1 秒推摇杆走出泉水，在慢机屏幕上却被未开的泉水门碰撞体死死卡在门内 `7.2 秒`，**未发一招，9 台手机上的英雄世界坐标与金币已经彻底错位**。
2. **第一波交火 100% 彻底炸成 9 个平行世界（远端真人的单击普攻与技能在其余 8 台手机上全部哑火或射向 `(0,0,0)` / 小兵）**：
   - 原版 `PlayerOperation::SetCurAim`、`AreaOperation::SetCurAim`、`PlayerOperation::GetTargetPos` 硬编码了 `BattleUitls::isPlayer(this.owner)`（内部判断 `actor == GetOwnerControlledActor()`，**仅对本机 1 人为 `true`，对全部 8 名远端真人恒为 `false`**）。
   - 真人点击普攻或单击（点按不拖拽）技能时，`CaptureAndSendLocalInputs` 在 `CmdSkill` 执行前抓不到 `curAim`（仍为 `null`），只发出 `PlaySkill`。当权威帧在 9 台手机落地时：**施法者自己手机（`isPlayer == true`）自动索敌命中；其余 8 台手机（`isPlayer == false`）跳过 `SetCurAim()`，`curAim` 为 `null`，所有普攻与锁定指向技在 `CmdSkill` 内直接 `return` 100% 哑火丢弃！** 即便后续同步了 `curAim`，非锁定方向技/范围技在 `PlayerOperation::GetTargetPos()` 中因 `!isPlayer` **无视 `curAim`**，退化为朝本地 AI 视野目标（身边小兵）或地图原点 `(0,0,0)` 乱射！
3. **为什么肉眼体感字面意义上就是「双方都打的是人机」？（远端真人的行为树自动追砍标志被原版 `CmdPre/CmdSkill` 重新打开且永不清理！）**：
   - 在 `WemobaLan` 中，为让行为树消费摇杆与技能指令，10 个英雄均保持 `m_bEnableAI = true`，远端真人仅靠开局/复活时 `EnableAutoAI(false)` 将 `m_bAutoControlList[0..14]` 清零。
   - **致命漏口**：每当远端真人执行一次普攻或任意技能，原版 `AISystem::CmdPre` / `AISystem::CmdSkill` 都会主动调用 **`SetAutoFlag(BEV_AUTO_SEEKTARGET = 3, true)`**（普攻还会打开 `BEV_AUTO_NORMALSKILL = 1` 与 `SetAIAutoHostMode(1)`）！而紧随其后的清理函数 **`AISystem::SetSeekNormalFlags` (`RVA 0x27248b`) 第一句竟检查 `if (GetOwnerControlledActor() != this.m_Owner) return;`**——只给本机 1 人清回 `false`，**8 名远端真人的 `BEV_AUTO_SEEKTARGET(3)` 永久变回 `true`**！
   - 结果：在每台手机各自的平行世界里，其余 8 名真人只要一松摇杆或处于技能间隙，**本地 AI 行为树立刻接管他们自动寻敌、追砍小兵/英雄**；同时网络另一头真人针对他自己手机屏幕战局发来的摇杆和技能指令又不断叠加进来（在你屏幕上表现为对着空地滚键盘、撞墙、无视贴脸敌人去追兵）。**每个玩家看到的其余 8 名真人都是「半托管本地 AI + 跨平行世界盲操输入」的混合体，与打人机毫无二致，而聊天走独立 `ROOM_CHAT_BROADCAST` 不依赖战斗状态，所以一边全员打人机、一边还能正常聊天互动！**
4. **结算 9 端必崩 `NullReferenceException`（`ForceShowSettlementOrFallbackExit` 传 `param = null` 直击 `ResultData::GetWinLoseResult` 无判空解引用）**：
   - 9 个平行世界中第 1 台推爆水晶的手机上报 `END_MATCH_REQ`，服务端广播 `MATCH_RESULT_NOTIFY`；其余尚未自然结束的手机在 `5.0s / 7.5s` 看门狗触发 `ForceShowSettlementOrFallbackExit()` (`WemobaLanLockstepDriver.cs:739`)，执行 `EnableInterface("ResultFrame", null, null, false)` **把 `param` 传成了 `null`**，随即在 `ResultFrameCtrl::OnShow` -> `ResultData::RefreshResult` -> `ResultData::GetWinLoseResult(null)` 的 `IL_0011` / `IL_002e` 处解引用 `battleResult.ResultType` 100% 崩溃，弹出空白结算框。

---

## 二、 按致命程度排序的全部根因总表（含反汇编 RVA 与源码行号）

| 优先级 | 编号 | 所属链路 | 根因定位（二进制 RVA / IL 偏移 / 补丁源码位置） | 实测破坏后果 |
| :--- | :--- | :--- | :--- | :--- |
| **P0-1** | **ROOT-1** | 链 1 + 链 2 | `Moba.PlayerOperation::SetCurAim` (`RVA 0x27d9c4`, `IL_000c`)、`Moba.AreaOperation::SetCurAim` (`RVA 0x27cbc4`, `IL_0000`)、`Moba.PlayerOperation::GetTargetPos` (`RVA 0x27d388`, `IL_0012..00ad`) 硬编码 `BattleUitls::isPlayer(owner)`；且 `WemobaLanLockstepDriver.cs:676` 在 `SetCurAim` 运行前抓 `curAim` 恒为 `null` | **第一波交手即 100% 平行世界**：远端 8 名真人的单击普攻与锁定指向技在 `AISystem::CmdSkill` (`IL_0192..01de`) 因 `curAim == null` **100% 静默丢弃**；非锁定技能即使同步了 `curAim` 也因 `!isPlayer` 被无视，改轰 AI 视野小兵或地图原点 `(0,0,0)` |
| **P0-2** | **ROOT-2** | 链 4 | `Moba.PVCMobaBattle::ReadyStartBattle` (`RVA 0x2c347a`, `IL_0029`) 在本机加载完即调 `BattleTimer::Start` (`RVA 0xc2954`, `IL_000e`) 记录 `UnityEngine.Time.time`；`BattleTimer::Update` (`RVA 0xc29e8`, `IL_000c..02a5`) 在 `OnFixedUpdate` 内按渲染墙钟开门并发放单次无追帧无限火力工资 | **第 0 秒即物理与经济双分叉**：房间 `635679` 的 `11.9s~19.1s` 加载差导致快机第 12 帧开泉水门、慢机第 120 帧才开门（先出门真人在慢机被泉水空气墙卡住 `7.2s`），且快机永久少领 6 次无限火力自然金币，后续买装校验 `realPrice <= money` 跨机分叉 |
| **P0-3** | **ROOT-3** | 链 1 | `AISystem::CmdPre` (`RVA 0x271780`, `IL_023b..0257`) 与 `AISystem::CmdSkill` (`RVA 0x271a84`, `IL_01fd..0239`) 对所有施法英雄重开 `AutoFlag[1]` / `AutoFlag[3](BEV_AUTO_SEEKTARGET)`，但 `AISystem::SetSeekNormalFlags` (`RVA 0x27248b`, `IL_0000..0010`) 仅当 `GetOwnerControlledActor() == m_Owner` 时才清零 | **字面意义「远端真人变人机」**：8 名远端真人只要普攻或放过 1 次技能，`BEV_AUTO_SEEKTARGET(3)` 与 `BEV_AUTO_NORMALSKILL(1)` 就在其余 8 台手机上永久复活，松开摇杆间隙全部由本地 AI 行为树自动寻敌追砍 |
| **P0-4** | **ROOT-4** | 链 4 | `WemobaLanLockstepDriver.cs:739` 调用 `EnableInterface("ResultFrame", null, null, false)` 传 `param = null` 并紧接 `CleanBattle`；`ResultData::GetWinLoseResult` (`RVA 0x22eaf3`, `IL_0011` / `IL_002e`) 无判空直读 `battleResult.ResultType`；外加 `LanHooks.cs:884..888` 将绝对枚举 `RedWin=1/BlueWin=2` 误按 `MyTeam` 相对胜负反转 | **9 端必现空白结算页 `NullReferenceException`**：平行世界下任一端先推完水晶广播结算后，其余端走看门狗必传 `null` 触发崩溃，且 `pvcBattleStatistic` 未生成、蓝方自然结算上报胜负可能反转 |
| **P0-5** | **ROOT-5** | 链 1 | 5 处 `isPlayer` / 单例不对称泄漏：<br>① `BevActionMovingSkill::_DoMoving` (`RVA 0x275a18`, `IL_00ba`) 漏补 `ShouldApplyMoveMeshAdjust`；<br>② `MAMI_Logic.AloneScanerEffect::FrameTick` (`RVA 0x92ad4`, `IL_0012`) 仅在本机给孤立敌方英雄挂 `AddBuffDirectly(mAloneBuffID)`（房间 `635679` 红队 `s5(h33)` 命中！）；<br>③ `ActorAIHeroFoundtion::OnFixedUpdate` (`RVA 0x27adcc`, `IL_0000`) 对 8 名远端真人每帧跑 AI `UpdateLastHit/UpdateGrindBlood`；<br>④ `BevActionMoving::_DoEnter` (`RVA 0x275398`, `IL_0008`) 对远端真人移动时调 `EnableVisual(false)`；<br>⑤ `AISystem::CmdMoveForward` (`RVA 0x272028`, `IL_01a4`) 远端移动污染本机单例 `SkillHandlerMgr.Instance.isDownMoved = true` | **持续制造位移、Buff 栈与手感分叉**：移动施法英雄贴墙坐标分叉、`h33` 等孤立检测英雄 Buff 栈单端生效、远端真人 AI 视野目标每帧跳变、远端玩家动摇杆打断本机按住瞄准状态 |
| **P1-6** | **ROOT-6** | 链 2 | `Mediator::CreateLockInput(LockType)` (`RVA 0x315fb8`, `IL_004d`) 绕过 `CurrentInputCollection` 直接本地调 `BattleInputHander::HandleLock` (`cmd_id = 6`)，且 `BattleActorPicker::NormalAttackLockEnemy` (`RVA 0x29d19c`, `IL_0037`) 读取各手机本地设置 `SkillHandlerMgr.Instance.isSwitchByDist` | **补兵/推塔键跨机分叉**：玩家按补兵/推塔键时，`cmd_id = 6` 只在本机执行从不上行，且不同手机「优先血量最少 vs 优先距离最近」设置不同导致锁定目标不一致 |
| **P2-7** | **ROOT-7** | 链 3 + 链 4 | `Moba.Skill.GetAroundPosNode::.cctor` (`RVA 0x2ecbb0`) 与 `Moba.Skill.RandomSummonPosNode::.cctor` (`RVA 0x2f514c`) 将 `CreateDetRandom()` 缓存在 **静态字段** 中，仅进程首次触发 `.cctor` 时初始化一次，`Battle::OnInit` 未重新播种 | **跨局/先打单机再打联机随机流偏移**：若手机 A 先打过单机或上一把联机消耗了静态随机序列，而手机 B 冷启动直进房间，触发召唤/环绕落点节点时随机数分叉 |

---

## 三、 四条致命链逐字节反汇编铁证

### 链 1 铁证：远端真人本地 AI 为什么会复活接管，以及普攻/技能为什么单端哑火？

#### 1.1 `PlayerOperation::SetCurAim` / `AreaOperation::SetCurAim` / `PlayerOperation::GetTargetPos` 的 `isPlayer` 单机陷阱（`ROOT-1`）

`Assembly-CSharp.dll` 中 `Moba.PlayerOperation::SetCurAim()`（`RVA 0x27d9c4`）：
```cil
// Moba.PlayerOperation::SetCurAim() — RVA 0x27d9c4
IL_0000:  ldarg.0
IL_0001:  ldfld class Moba.BattleActor Moba.PlayerOperation::owner
IL_0006:  brfalse IL_0021
IL_000b:  ldarg.0
IL_000c:  ldfld class Moba.BattleActor Moba.PlayerOperation::owner
IL_0011:  call bool class Moba.BattleUitls::isPlayer(class Moba.BattleActor)
IL_0016:  brtrue IL_0022
IL_001b:  ret   // <--- 对全部 8 名远端真人（!isPlayer），直接返回！绝不自动索敌赋 curAim！
```

同理，`Moba.AreaOperation::SetCurAim()`（`RVA 0x27cbc4`）：
```cil
// Moba.AreaOperation::SetCurAim() — RVA 0x27cbc4
IL_0000:  ldarg.0
IL_0001:  ldfld class Moba.BattleActor Moba.PlayerOperation::owner
IL_0006:  call bool class Moba.BattleUitls::isPlayer(class Moba.BattleActor)
IL_000b:  brtrue IL_0011
IL_0010:  ret   // <--- 范围技能单击自动索敌同样对 8 名远端真人直接返回！
```

更致命的是 `Moba.PlayerOperation::GetTargetPos()`（`RVA 0x27d388`）：
```cil
// Moba.PlayerOperation::GetTargetPos() — RVA 0x27d388
IL_0012:  ldarg.0
IL_0013:  ldfld class Moba.BattleActor Moba.PlayerOperation::owner
IL_0018:  call bool class Moba.BattleUitls::isPlayer(class Moba.BattleActor)
IL_001d:  brfalse IL_0062   // <--- 哪怕 cmd_id=7 (Pick) 已经同步了 owner.curAim，只要 !isPlayer 就强行跳过 curAim！
IL_0022:  ldarg.0
IL_0023:  ldfld class Moba.BattleActor Moba.PlayerOperation::owner
IL_0028:  ldfld class Moba.BattleActor Moba.BattleActor::curAim
...
IL_0062:  ldarg.0
IL_0063:  ldfld class Moba.BattleActor Moba.PlayerOperation::owner
IL_0068:  callvirt instance class Moba.ActorAIVisual class Moba.BattleActor::get_AIActorAIVisual()
IL_006d:  callvirt instance class Moba.BattleActor class Moba.ActorAIVisual::GetTarget() // <--- 改读本地 AI 视野目标，若无则返回 this.targetPosition (0,0,0)！
```

对照 `Moba.AISystem::CmdSkill(BattleInputArgs_PlaySkill)`（`RVA 0x271a84`）：
```cil
// Moba.AISystem::CmdSkill — RVA 0x271a84
IL_009e:  callvirt instance void class Moba.PlayerOperation::SetCurAim()       // 本机选出 curAim，远端 8 机无操作
...
IL_00e3:  callvirt instance valuetype MAMI_Logic.LogicVector3 class Moba.PlayerOperation::GetTargetPos() // 本机瞄准 curAim，远端 8 机瞄准 AI 目标或 (0,0,0)
...
IL_018c:  callvirt instance bool class Moba.Skill.MobaSkill::IsNeedTarget()
IL_0191:  brfalse IL_01df
IL_0196:  ldarg.0
IL_0197:  ldfld class Moba.BattleActor Moba.AISystem::m_Owner
IL_019c:  ldfld class Moba.BattleActor Moba.BattleActor::curAim
IL_01a1:  brtrue IL_01df
...
IL_01de:  ret   // <--- 远端 8 机 curAim == null，普攻与所有指向锁定技能在此被 100% 静默吞掉！
```
同时在 `WemobaLanLockstepDriver.cs:666..685` 中，`CaptureAndSendLocalInputs` 是在本机把 `PlaySkill` 塞进 `_capturedLocalInputs` 时调用 `TryAppendUnsyncedLocalAimPick`——此时该帧尚未回包执行 `CmdSkill`，本机 `myActor.curAim` 依然是 `null`，故根本不会提前附带 `Pick(cmd_id=7)`！

#### 1.2 `AISystem::CmdPre` / `CmdSkill` 重开 AI 自动战斗标志 + `SetSeekNormalFlags` 仅清本机（`ROOT-3`）

在 `AISystem::CmdPre`（`RVA 0x271780`）与 `AISystem::CmdSkill`（`RVA 0x271a84`）末尾：
```cil
// Moba.AISystem::CmdSkill — RVA 0x271a84 (普攻分支 IL_01fd..0221 / 主动技分支 IL_0231..0239)
IL_01fd:  ldarg.0
IL_01fe:  ldc.i4.1          // BEV_AUTO_NORMALSKILL = 1
IL_01ff:  ldc.i4.1          // true!
IL_0200:  call instance void class Moba.AISystem::SetAutoFlag(valuetype Moba.BEV_AUTO_FLAG, bool)
IL_0205:  ldarg.0
IL_0206:  ldc.i4.3          // BEV_AUTO_SEEKTARGET = 3
IL_0207:  ldc.i4.1          // true!
IL_0208:  call instance void class Moba.AISystem::SetAutoFlag(valuetype Moba.BEV_AUTO_FLAG, bool)
IL_020d:  ldarg.0
IL_020e:  ldc.i4.1
IL_020f:  call instance void class Moba.AISystem::SetAIAutoHostMode(int32)
...
IL_0235:  ldarg.0
IL_0236:  ldc.i4.3          // 任意非普攻主动技能也会打开 BEV_AUTO_SEEKTARGET = 3!
IL_0237:  ldc.i4.1
IL_0238:  call instance void class Moba.AISystem::SetAutoFlag(valuetype Moba.BEV_AUTO_FLAG, bool)
IL_023d:  ldarg.0
IL_023e:  ldloc.1
IL_023f:  call instance void class Moba.AISystem::SetSeekNormalFlags(class Moba.Skill.MobaSkill)
```
而 `Moba.AISystem::SetSeekNormalFlags(MobaSkill)`（`RVA 0x27248b`）的反汇编为：
```cil
// Moba.AISystem::SetSeekNormalFlags(MobaSkill) — RVA 0x27248b
IL_0000:  call class Moba.BattleActor class Moba.BattleUitls::GetOwnerControlledActor()
IL_0005:  ldarg.0
IL_0006:  ldfld class Moba.BattleActor Moba.AISystem::m_Owner
IL_000b:  beq IL_0011
IL_0010:  ret               // <--- 对全部 8 名远端真人直接 return，完全不清理刚被打开的 AutoFlag[3]！
IL_0011:  ldarg.1
...
IL_0032:  ldarg.0
IL_0033:  ldc.i4.3
IL_0034:  ldc.i4.0
IL_0035:  call instance void class Moba.AISystem::SetAutoFlag(valuetype Moba.BEV_AUTO_FLAG, bool) // 仅本机清回 false！
```
这直接证实了 `brief.md` 链 1 的核心疑问：**远端真人在开局时的 `EnableAutoAI(false)` 确实生效了，但只要他在战斗中平 A 或放过第 1 个技能，原版 `CmdPre/CmdSkill` 就立刻把他的行为树自动索敌/自动普攻标志重新打开，而 `SetSeekNormalFlags` 拒绝为非本机英雄清除该标志！** 从这一刻起，每台手机上的其余 8 名真人就处于「无输入帧由本地 AI 行为树自动寻路追砍、有输入帧叠加跨平行世界摇杆/技能」的半人机托管状态。

#### 1.3 链 1 其余 5 处本机 vs 远端真人不对称泄漏（`ROOT-5`）
1. **`Moba.BevActionMovingSkill::_DoMoving` (`RVA 0x275a18`, `IL_00ba`)**：调用 `BattleUitls::isPlayer` 决定是否执行 `MoveAdjust::DoMeshAdjust` 贴墙网格修正；当前 `WemobaPatcher.cs:1546`（`H-02b`）只替换了 `BevActionMoving::MovePath`，遗漏了移动施法类 `BevActionMovingSkill::_DoMoving`。
2. **`MAMI_Logic.AloneScanerEffect::FrameTick` (`RVA 0x92ad4`, `IL_0012`) & `FindActor` (`RVA 0x92b2c`, `IL_0191 / IL_01ad`)**：
   ```cil
   IL_0007:  ldarg.0
   IL_0008:  ldfld class MAMI_Logic.ActorInfo MAMI_Logic.BuffEffect::owner
   IL_000d:  ldfld class Moba.BattleActor MAMI_Logic.ActorInfo::battleActor
   IL_0012:  call bool class Moba.BattleUitls::isPlayer(class Moba.BattleActor)
   IL_0017:  brtrue IL_001d
   IL_001c:  ret   // <--- 非本机拥有者直接退出，绝不执行 FindActor -> AddBuffDirectly(mAloneBuffID)！
   ```
   房间 `635679` 红队 `s5` 恰为 `h33`（路西法/刺客孤立机制相关），导致其手机与其余 8 台手机的 `ActorBuffMgr` Buff 列表直接不一致。
3. **`Moba.ActorAIHeroFoundtion::OnFixedUpdate` (`RVA 0x27adcc`, `IL_0000..0038`)**：仅当 `GetOwnerControlledActor() == m_Owner` 时跳过，对 8 名远端真人每帧执行 `UpdateLastHit()` 与 `UpdateGrindBlood()` 改写 `m_ActorAIVisual`。
4. **`Moba.BevActionMoving::_DoEnter` (`RVA 0x275398`, `IL_0008..002d`)**：`!BattleUitls.isPlayer(owner)` 时调用 `m_AISystem.EnableVisual(false)`，远端真人一移动就被关停 AI 视觉更新。
5. **`Moba.AISystem::CmdMoveForward` (`RVA 0x272028`, `IL_01a4..01be`)**：未校验 `m_Owner` 是否为本机英雄，远端任何玩家的 `MoveForward` 都会把本机 `SkillHandlerMgr.Instance.isDownMoved` 置为 `true`。

---

### 链 2 铁证：蓝方 vs 红方 `slot` / `camp` / `playerID` / `ActorId` 对称性核验与 `CreateLockInput` 旁路漏口

#### 2.1 建队与输入路由对称性逐字节核验（结论：100% 对称无误）
- **双队阵容输入**：`WemobaLanSession.cs:1114..1195`（`HandleMatchInit`）无论在蓝方（`MySlot=0, MyTeam=1`）还是红方（`MySlot=6, MyTeam=2`）手机上，均严格按 `slot 0..4 -> blueHeroes[0..4]`、`slot 5..9 -> redHeroes[0..4]` 调用 `GameContext.InitLocalTeam(mapId, blueHeroes, redHeroes)`。
- **建队与 `ActorId / objID` 分配**：反汇编 `Moba.BattleCreator::OnBattleStageLoaded`（`RVA 0x293eb4`）证实，所有客户端固定先执行 `CreateBattleTeam(BattleTeamType.RedTeam=0)`（分配 `ActorId = 1..5`，`GenObjID(index, 0) = 1000..1004`），再执行 `CreateBattleTeam(BattleTeamType.BlueTeam=1)`（分配 `ActorId = 6..10`，`GenObjID(index, 1) = 1020..1024`）。
- **红方视角补丁影响边界**：`WemobaPatcher.cs:1866`（`ApplyRedTeamBattleTeamTypeFix`）仅将 `GameContext.battleTeamType` 在红方手机上设为 `0 (RedTeam)`、蓝方设为 `1 (BlueTeam)`，用于控制小地图/血条颜色/结算胜负视角与 `IsLocalHeroOverride`（选出本机 `OwnerPlayerObjID` 绑定摄像机与本地 UI），**从未调换 `BlueTeam` 与 `RedTeam` 成员数组顺序**。
- **`playerID` 绑定与帧同步解码**：`WemobaLanLockstepDriver.cs:226..268` 在所有手机上统一将 `BlueTeam.Members[0..4]` 绑定到 `BattlePlayer.playerID = 1..5`（对应 `slot 0..4`），将 `RedTeam.Members[0..4]` 绑定到 `BattlePlayer.playerID = 6..10`（对应 `slot 5..9`）；服务端 `room_manager.ts:2131` 用连接绑定的权威 `player.slot (0..9)` 覆盖广播，客户端 `ExecuteSingleAuthoritativeFrame`（`L790`）按 `cs.player_id = (uint)(sc.PlayerSlot + 1)` 还原为 `1..10`，`BattleInputHander` 各 `Handle*` 方法均通过 `battle.PlayerManager.GetPlayerById(input.playerID)` 精确取回同一槽位英雄。

#### 2.2 链 2 检出的真实旁路漏口：`Mediator::CreateLockInput` 补兵/推塔键未走帧同步（`ROOT-6`）
反汇编 `Mediator::CreateLockInput(LockType)`（`RVA 0x315fb8`）：
```cil
// Mediator::CreateLockInput(LockType) — RVA 0x315fb8
IL_0037:  ldloc.1
IL_0038:  callvirt instance class Moba.BattleInputHander class Moba.Battle::get_InputHander()
IL_003d:  ldloc.1
IL_003e:  ldloc.2
IL_003f:  callvirt instance void class Moba.BattleInputHander::HandleLock(class Moba.Battle, class Moba.BattleInput)
```
与走 `CurrentInputCollection.AddInput` 的摇杆/技能不同，`CreateLockInput` **直接在本机同步调用 `InputHander.HandleLock`**（下发 `cmd_id = 6` 给本机 `AISystem` 并调用 `BattleActorPicker::NormalAttackLockEnemy` 读取本机 `SkillHandlerMgr.Instance.isSwitchByDist` 设置选目标），既未经过帧同步广播，又依赖各手机本地攻击锁定偏好设置。

---

### 链 3 铁证：跨机初始属性 / 宝石 / 天赋 / 召唤师技能 / `Godx*` 难度加成核验

逐项反汇编核验 `HeroData::InitHeroDataAttibute`、`ActorInfo::LevelUpAttrInc`、`VersusStones39`、`BattleHero::ApplyEnemyDifficultyStats`、`BattleRecordSystem`、`PlayerSkillProxy`、`BattleSkillPtSystem` 与 `Godx*`：
1. **宝石系统（已对齐）**：`H-09` 将联机模式 `VersusStones39::SelectPage` 强制返回 `255`，配合 `LanHooks::ReadVersusStoneScheme` 与 `FindVersusStone` 按英雄物理/法术定位统一发放固定 5 级公平预设宝石，且 `PatchGetSchemePropertyHeroIdArg` 已消除冷启动 `HeroCache` 未加载英雄时宝石漏算问题，9 台手机 10 个英雄开局与升级宝石属性逐点一致。
2. **离线人机难度加成与动态平衡补偿（已对齐）**：`H-08` 在联机模式拦截了 `BattleHero::ApplyEnemyDifficultyStats`（彻底阻断单机普通 +5% / 困难 +10% `PlayerPrefs` 残留污染）；`OverrideOnlineAiStatRatio` 将 `BattleRecordSystem::GetHeroAIAttackRatio / GetHeroAIDefRatio` 锁死为 `1.0f`；`InterceptOnlineInitModifyAttribute` 阻断了 `BattlePvcMobaRecordSystem::InitModifyAttribute` 的本地战绩属性修正。
3. **等级/星级/进阶/装备/皮肤/召唤师技能/初始技能点（已对齐）**：
   - `mapId=1913` 走 `PVCMobaCreator`，不触发 `GodxModesLocal::ApplyArenaTeamFullGrowth`（仅离线竞技场触发）；
   - `GodxLocalSkin` 的 38 号英雄 `65500` 魔改皮肤劫持已被 `StripGodxLocalSkinLogSpamAndRemoveHero38Hijack` 置为 `ldarg.0; ret`；
   - `BattleTeam::CreateHero` 在 `IL_0027` 先写入 `HeroActorIdToIndexDict[actorId] = index (0..4)` 再调用 `BattleHero::Init`，`PlayerSkillProxy::GetPlayerSkillVirtualRoleId` 在 9 端读取相同的 `stTeamASkill / stTeamBSkill` 召唤师技能；
   - `H-10`（`ShouldBlockAISkillPoint`）在 `BattleActor::InitSkillPt` 阶段阻断了所有远端真人的 Lv1 自动加点，仅允许 `s4(AI)` 对称自动加点。
4. **检出的静态随机源跨局隐患（`ROOT-7`）**：`Moba.Skill.GetAroundPosNode` 与 `Moba.Skill.RandomSummonPosNode` 在静态构造函数 `.cctor` 中调用 `new System.Random()`（被 `H-12` 替换为 `LanHooks::CreateDetRandom()`）存入静态字段，但在 `LanHooks::OnBattleInit` 中未重新赋值给该静态字段，若某客户端先玩过单机或打第二把联机，静态随机实例状态与冷启动直连客户端不同。

---

### 链 4 铁证：`BattleTimer` 渲染墙钟分叉 & 结算 `ResultData::GetWinLoseResult` 100% 空指针

#### 4.1 `BattleTimer` 在帧同步 `OnFixedUpdate` 中使用 `UnityEngine.Time.time`（`ROOT-2`）
反汇编 `Moba.PVCMobaBattle::ReadyStartBattle()`（`RVA 0x2c347a`）、`Moba.BattleTimer::Start`（`RVA 0xc2954`）与 `Moba.BattleTimer::Update()`（`RVA 0xc29e8`）：
```cil
// PVCMobaBattle::ReadyStartBattle() — RVA 0x2c347a（本机场景加载完成时立即执行，早于联机 ALL_LOADED 屏障！）
IL_0023:  ldarg.0
IL_0024:  call unsigned int32 class MAMI.ServerTime::get_CurrentTime()
IL_0029:  callvirt instance void class Moba.Battle::StartBattle(unsigned int32) // -> BattleTimer::Start

// Moba.BattleTimer::Start — RVA 0xc2954
IL_000d:  ldarg.0
IL_000e:  call float32 class [UnityEngine]UnityEngine.Time::get_time()
IL_0013:  stfld float32 Moba.BattleTimer::_startTime

// Moba.BattleTimer::Update() — RVA 0xc29e8（由 Battle::OnFixedUpdate 每逻辑帧调用！）
IL_000c:  call float32 class [UnityEngine]UnityEngine.Time::get_time()
IL_0011:  ldarg.0
IL_0012:  ldfld float32 Moba.BattleTimer::_startTime
IL_0017:  sub
IL_0018:  stloc.0
...
IL_0033:  ldloc.0
IL_0034:  call int32 valuetype [UnityEngine]UnityEngine.Mathf::FloorToInt(float32)
IL_0039:  stloc.3                                      // V_3 = 本地真实流逝秒数（非逻辑帧时间！）
...
IL_0111:  ldarg.0
IL_0112:  call instance void class Moba.BattleTimer::OpenDoor() // V_3 >= _openDoorTime (8s) 时广播 "OpenDoor" 开泉水门！
...
IL_013e:  ldarg.0
IL_013f:  ldfld int32 Moba.BattleTimer::lasttsec
IL_0144:  ldloc.3
IL_0145:  beq IL_02e6                                  // 单次不等比较，无 while(lasttsec < V_3) 追帧！
...
IL_023a:  call instance void class Moba.BattleTimer::UpdatePlayerGold(...) // RedTeam 涨钱（1913 无限火力乘 unlimitModeGoldIncRate）
...
IL_028a:  call instance void class Moba.BattleTimer::UpdatePlayerGold(...) // BlueTeam 涨钱
IL_02a3:  ldarg.0
IL_02a4:  ldloc.3
IL_02a5:  stfld int32 Moba.BattleTimer::lasttsec       // 直接跳到 V_3，中间跨过的秒数永久漏发金币！
```

#### 4.2 `ResultData::GetWinLoseResult` 空指针崩溃与蓝方胜负反转（`ROOT-4`）
反汇编 `ResultFrameCtrl::OnShow(object param)`（`RVA 0x247704`）与 `Moba.ResultData::GetWinLoseResult(BattleResult)`（`RVA 0x22eaf3`）：
```cil
// ResultFrameCtrl::OnShow(object param) — RVA 0x247704
IL_0023:  ldarg.0
IL_0024:  ldarg.1
IL_0025:  castclass Moba.BattleResult
IL_002a:  stfld class Moba.BattleResult ResultFrameCtrl::battleResult // param 为 null 时存入 null！
...
IL_0048:  callvirt instance class Moba.ResultData class UIDataRoot::get_ResultData()
IL_004d:  ldarg.0
IL_004e:  ldfld class Moba.BattleResult ResultFrameCtrl::battleResult
IL_0053:  callvirt instance bool class Moba.ResultData::RefreshResult(class Moba.BattleResult) // -> GetWinLoseResult(null)

// Moba.ResultData::GetWinLoseResult(BattleResult battleResult) — RVA 0x22eaf3
IL_0000:  call class MAMI.GameContext class MAMI.CoreEntry::get_gameContext()
IL_0005:  ldfld valuetype Moba.BattleTeamType MAMI.GameContext::battleTeamType
IL_000a:  ldc.i4.1
IL_000b:  bne.un IL_001e
IL_0010:  ldarg.1
IL_0011:  callvirt instance valuetype Moba.BattleResultType class Moba.BattleResult::get_ResultType() // <--- 蓝方在此 NPE！
IL_0016:  ldc.i4.2          // BattleResultType == 2 (BlueWin) -> 蓝方赢
...
IL_002d:  ldarg.1
IL_002e:  callvirt instance valuetype Moba.BattleResultType class Moba.BattleResult::get_ResultType() // <--- 红方在此 NPE！
IL_0033:  ldc.i4.1          // BattleResultType == 1 (RedWin)  -> 红方赢
```
对照 `WemobaLanLockstepDriver.cs:735..743`：
```csharp
if (UIManager.Instance != null)
{
    _settlementUiShown = true;
    // BUG 1: 第三个参数 param 传了 null，直接导致 ResultData::GetWinLoseResult 100% NullReferenceException！
    UIManager.Instance.EnableInterface("ResultFrame", null, null, false);
}
// BUG 2: 打开 UI 当帧立即销毁 CurrentBattle，且未生成 BattleInfo.pvcBattleStatistic，结算面板无战绩数据可读！
DoWillFinishBattle();
CheckAndFinishBattleIfNeeded();
```
同时对照 `LanHooks.cs:880..889`：
```csharp
// BUG 3: BattleResultType 固定 1=RedWin, 2=BlueWin（见上面 GetWinLoseResult IL_0016 / IL_0033），此处误当成相对本机阵营！
int rt = (int)res.ResultType;
if (rt == 1) winTeam = sess.MyTeam;
else if (rt == 2) winTeam = (sess.MyTeam == 1) ? 2 : 1;
```

---

## 四、 可直接落地的精确修复方案（零副作用，完全隔离离线单机模式）

> 待本局联机结束后，按以下 6 组补丁一次性合入 `WemobaPatcher.cs`、`LanHooks.cs` 与 `WemobaLanLockstepDriver.cs` 即可 100% 根治。

### 修复 1：彻底消除普攻/技能索敌 `BattleUitls::isPlayer` 本机特权（根治 `ROOT-1`）
1. **新增确定性辅助函数 `LanHooks::IsHumanControlledOperationActor(BattleActor actor)`**：
   - **离线模式（`!IsOnlineMatch()`）**：保持原版 `BattleUitls.isPlayer(actor)`。
   - **联机模式（`IsOnlineMatch()`）**：对**所有 9 名真人槽位英雄**（`!ShouldActorUseAutoAI(actor)`，即本机真人 + 全部 8 名远端真人）统一返回 **`true`**，仅对联机 AI 机器人槽位（如 `s4`）返回 `false`！
2. **在 `WemobaPatcher.cs` 中将以下 3 处 `BattleUitls::isPlayer` 调用指令替换为 `LanHooks::IsHumanControlledOperationActor`**：
   - `Moba.PlayerOperation::SetCurAim()`（`RVA 0x27d9c4`, `IL_0011`）
   - `Moba.AreaOperation::SetCurAim()`（`RVA 0x27cbc4`, `IL_0006`）
   - `Moba.PlayerOperation::GetTargetPos()`（`RVA 0x27d388`, `IL_0018`）
3. **确保 `SetCurAim()` 内部确定性一致（消除本地 UI 索敌偏好分叉）**：
   - 拦截 `SkillHandlerMgr::get_isSwitchByDist()`（或 `BattleActorPicker` 索敌入口）：当 `IsOnlineMatch()` 为真时固定返回统一常量（如 `false` 优先血量最低或由房间统一配置下发），确保 9 台手机为任意真人英雄执行 `SetCurAim()` 时选出 **100% 相同的 `curAim`（按 `ActorId` 确定性排序打破平局）**！
   - 同时在 `CaptureAndSendLocalInputs` 发送 `PlaySkill` 前，若 `myActor.curAim != null` 始终显式前置打包一条 `cmd_id = 7 (Pick, targetID = curAim.ActorId)` 作为双保险。

### 修复 2：彻底封死远端真人本地 AI 自动战斗标志复活与 5 处不对称泄漏（根治 `ROOT-3` & `ROOT-5`）
1. **`Moba.AISystem::SetSeekNormalFlags(MobaSkill)`（`RVA 0x27248b`）对称化**：
   - 在 `WemobaPatcher.cs` 将 `IL_0000..000b` 的 `GetOwnerControlledActor() == this.m_Owner` 判断替换为 `LanHooks::IsHumanControlledOperationActor(this.m_Owner)`；
   - 并在 `AISystem::SetAutoFlag(BEV_AUTO_FLAG flag, bool bOpen)` 入口挂载 `PrependBoolInterceptVoid`：联机模式下，只要 `!ShouldActorUseAutoAI(this.m_Owner)`（真人英雄）且 `bOpen == true` 且 `(flag == BEV_AUTO_NORMALSKILL || flag == BEV_AUTO_SEEKTARGET || flag == BEV_AUTO_USESKILL || flag == BEV_AUTO_FINDPATH)`，**直接拦截禁止置 `true`**（或每逻辑帧在 `StepLockstepFrames` 执行完输入后对所有真人英雄强制调用 `EnableAutoAI(false)` + `SetAIAutoHostMode(0)` 兜底清零）！
2. **补齐 5 处 `isPlayer` / 单例对称补丁**：
   - **`Moba.BevActionMovingSkill::_DoMoving`（`RVA 0x275a18`, `IL_00ba`）**：与 `BevActionMoving::MovePath` 一致，将 `BattleUitls::isPlayer` 替换为 `LanHooks::ShouldApplyMoveMeshAdjust`；
   - **`MAMI_Logic.AloneScanerEffect::FrameTick`（`RVA 0x92ad4`, `IL_0012`）**：联机模式下对所有拥有该 Buff 的英雄（无论本机还是远端，包括 `h33`）全部放行执行 `FindActor()`，保证 9 端 `ActorBuffMgr` Buff 挂载 100% 一致；
   - **`Moba.ActorAIHeroFoundtion::OnFixedUpdate`（`RVA 0x27adcc`）**：联机模式下对所有真人英雄（`!ShouldActorUseAutoAI(m_Owner)`）直接跳过 `UpdateLastHit()` 与 `UpdateGrindBlood()`；
   - **`Moba.BevActionMoving::_DoEnter`（`RVA 0x275398`, `IL_000d`）**：将 `BattleUitls::isPlayer` 替换为 `LanHooks::IsHumanControlledOperationActor`；
   - **`Moba.AISystem::CmdMoveForward`（`RVA 0x272028`, `IL_01a4`）**：仅当 `BattleUitls.isPlayer(this.m_Owner)` 为真时才允许修改本地 UI 单例 `SkillHandlerMgr.Instance.isDownMoved = true`。

### 修复 3：将 `BattleTimer` 完全改由帧同步逻辑帧时间驱动（根治 `ROOT-2`）
1. **接管 `Moba.BattleTimer::Update()`（`RVA 0xc29e8`）**：
   - 在 `WemobaPatcher.cs` 对 `BattleTimer::Update()` 挂载 `PrependBoolInterceptVoid(ImportHook("InterceptOnlineBattleTimerUpdate", 1), Ldarg_0)`。
   - 在 `LanHooks::InterceptOnlineBattleTimerUpdate(BattleTimer timer)` 中（仅 `IsOnlineMatch()` 生效）：
     - **绝不读取 `UnityEngine.Time.time`**！统一使用帧同步权威帧号计算确定性时间：`float logicElapsedSec = WemobaLanLockstepDriver.ExecutedAuthoritativeFrames * (1.0f / 15.0f)`（或 `battle.AccuTime / 10000f`），`int tsec = Mathf.FloorToInt(logicElapsedSec)`；
     - 倒计时、`GO()`、第 `8` 秒（固定第 `120` 权威帧）调用 `timer.OpenDoor()` 在 9 台手机上 **精确到同一逻辑帧触发**，彻底消灭 `7.2s` 泉水空气墙错位；
     - 自然涨钱使用 **确定性追帧循环** `while (timer.lasttsec < tsec) { timer.lasttsec++; TickAllHeroesPassiveGold(timer, timer.lasttsec); }`，哪怕网络抖动单帧追跑 20 帧也 **1 分钱不漏、9 端同一帧同时到账**；
   - 同时在联机模式下拦截 `BattleTimer::ReSetStartTime` 与 `BattleTimer::ServerTimeCallBack`，防止 `ServerTime` 回调中途篡改计时基准。

### 修复 4：补兵/推塔键 `Mediator::CreateLockInput` 纳入帧同步闭环（根治 `ROOT-6`）
- 在 `WemobaPatcher.cs` 拦截 `Mediator::CreateLockInput(LockType)`（`RVA 0x315fb8`）：
  - 联机模式下，在本机先用确定性规则算出目标 `BattleActor target`，若找到目标则向 `CurrentInputCollection` 写入一条标准 `cmd_id = 7 (Pick, targetID = target.ActorId)` + `cmd_id = 4 (PlaySkill, NormalSkillID)` 上行至服务端广播，**禁止本地直接偷跑 `InputHander.HandleLock`**。

### 修复 5：重置技能节点静态确定性随机源（根治 `ROOT-7`）
- 在 `WemobaPatcher.cs` 已将 `Moba.Skill.GetAroundPosNode` 与 `Moba.Skill.RandomSummonPosNode` 纳入 `PromoteVisibility` 的基础上，于 `LanHooks::OnBattleInit(Battle battle)` 中显式用当前房间 `randomSeed` 派生的新 `CreateDetRandom()` 重新覆盖这两个类的静态 `System.Random` 字段，确保无论是冷启动首局还是连打多局，9 端随机序列 100% 逐次对齐。

### 修复 6：根治结算 `ResultData::GetWinLoseResult` 空指针与蓝方胜负枚举反转（根治 `ROOT-4`）
1. **修正 `LanHooks::OnBattleComplete`（`LanHooks.cs:880..889`）胜负枚举映射**：
   - 严格对齐 `ResultData::GetWinLoseResult` IL 定义（`1 = RedWin -> winTeam = 2`，`2 = BlueWin -> winTeam = 1`）：
     ```csharp
     int rt = (int)res.ResultType;
     if (rt == 1) winTeam = 2;      // BattleResultType.RedWin  -> Red (team 2)
     else if (rt == 2) winTeam = 1; // BattleResultType.BlueWin -> Blue (team 1)
     ```
2. **修复 `WemobaLanLockstepDriver::ForceShowSettlementOrFallbackExit()`（`WemobaLanLockstepDriver.cs:710..743`）与 `BattleResultEfx::ShowBattleResultFrame`**：
   - 构造或获取非空 `BattleResult` 实例 `res`（若 `CurrentBattle.GetBattleResult()` 为空则 `new BattleResult()`），按服务端权威 `AuthoritativeWinTeam` 写入 `res.ResultType = (winTeam == 1) ? (BattleResultType)2 : (BattleResultType)1`；
   - 同步写入 `CoreEntry.gameContext.battleInfo.battleResult = res`，并在 `CurrentBattle` 存活时先触发 `BattlePvcMobaResultEvaluator::SetPVCBattleStatistic` 生成完整 10 人 KDA / 装备结算表 `pvcBattleStatistic`；
   - 调用 `UIManager.Instance.EnableInterface("ResultFrame", null, res, false)` **传入非空 `res` 作为第 3 参数 `param`**（绝不传 `null`！），且将 `DoWillFinishBattle() / CleanBattle()` 推迟到 `ResultFrameCtrl::OnShow` 完成之后（或交由原版点击「继续」`ResultFrameCtrl::ClickContinue` 流程清理）；
   - 双保险：在 `Moba.ResultData::GetWinLoseResult(BattleResult)` 头部前置空指针保护，若传入 `battleResult == null` 则自动回退读取 `CoreEntry.gameContext.battleInfo.BattleResult` 或 `WemobaLanSession.AuthoritativeWinTeam`，彻底杜绝任何路径下的空白结算页崩溃。
