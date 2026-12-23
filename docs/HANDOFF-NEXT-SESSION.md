# WeMOBA LAN 下一会话无缝交接清单（HANDOFF）

> 更新时间：2026-12-23 16:45  
> 当前目标（用户明确指示）：**“尽量做到和官方联机一样的效果，做到能力范围里面最好的”**；严守“按官方原版机制只修 Bug、不魔改原版手感”；工作流由主控负责规划/验收/编包/上线，重活拆分派给本机 Gemini App（`gemini-app-run`）。

---

## 1. 当前环境、Git 基线与双包产物

- **工作目录**：`/Users/xianjuchuxiawushuiqi/全民超神`（主仓库 `/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan`）
- **官方原版包（已留档，100% 与 `v55` 同源 `1.21.1_134666`）**：
  - `/Users/xianjuchuxiawushuiqi/全民超神/com.tencent.tmgp.gods_1.21.1_134666.apk`（`504 MB`）
- **当前 Git 分支与标签**（`wemoba-lan/` 工作区干净）：
  - `main` / `v1.0-lan-stable` (`12aab49`)：初版稳定基线
  - `fix/batch-s-lan-stability` / `v1.1-pkg1-lan-fix` (`11b6519`)：包 1（联机首轮根治）
  - `feat/pkg2-android17-fullscreen` / `v1.2-pkg2-a17-fullscreen`（当前 `HEAD`）：包 2（在包 1 基础上叠加 `targetSdk=28` + `resources.arsc` 4B STORED 对齐 + 全品牌全面屏/挖孔屏双层适配）
- **双包独立签名 APK（`HD_MAP_MODE=orig`，5 道静态门禁全绿）**：
  - **包 1（纯联机稳定修复版，已无线推装在用户魅族手机上）**：
    `wemoba-lan/client-patch/out/wemoba-lan-pkg1-lan-fix-signed.apk`（`648 MB`，SHA-256 `124d571b8c266eb67f28913c5d5a03fc70890a72fac29f27896a4149b3b007c6`）
  - **包 2（包 1 + 全品牌全面屏/挖孔屏 + `targetSdk=28` + `resources.arsc` 4B 对齐）**：
    `wemoba-lan/client-patch/out/wemoba-lan-pkg2-a17-fullscreen-signed.apk`（`648 MB`，SHA-256 `c546d9c330c32e316c39846e6431f787c7ee0cb9ce846cc7cb1b6268b1ed3fcc`）
- **腾讯云线上中继服务端（已更新至包 1 代码，健康运行中）**：
  - 主机：`ubuntu@42.194.211.103`，TCP `19100`，本机健康检查 `http://127.0.0.1:19101/healthz` & `/rooms`
  - SSH 密钥路径：`"$HOME/Library/Mobile Documents/com~apple~CloudDocs/Documents/x.pem"`（**严禁读取或打印文件内容**）
  - 远端源码目录：`/home/ubuntu/wemoba-lan/src/`（`docker-compose.yml` 在 `/home/ubuntu/wemoba-lan/`，更新用 `rsync` 到 `src/` + `sudo docker compose up -d --build`）
- **用户真机无线 ADB**：`192.168.0.182:39173`（魅族 20 Infinity，`3192x1368` 21:9，安装用 `adb -s 192.168.0.182:39173 install --no-streaming -r -d ...`）
- **已实证的硬件/ROM 边界（红魔 10 Air / 骁龙 8 Gen 3 / RedMagicOS 11）**：
  - 实测安装报 `安装失败(-113) 系统不支持32位应用`（`INSTALL_FAILED_NO_MATCHING_ABIS`），属于该机型 ROM 砍掉 32 位 ABI 转译层的系统级限制（Unity 4.7.1f1 无 `arm64-v8a` 引擎），非改 APK 可突破，此类纯 64 位无转译 ROM 仅能通过 32 位虚拟机运行。

---

## 2. 已完成的全部深度审计报告（直接照图施工，严禁重复整包反汇编）

1. **【核心必读】官方原版 `1.21.1` 真联机 vs 现有补丁终极对比（路线 B 5 步根治蓝图）**：
   `wemoba-lan/audits/audit-official-apk-pvp-lockstep.md`
   - 实证官方 `PVPMobaBattle`（`GameType.PVP == 2`）是腾讯 C++ 权威战斗服状态同步，客户端关闭了全部 AI/刷兵/远端 `NavMeshAgent`，无官服源码不可能切路线 A；**坚定执行路线 B**。
   - 揪出包 1 仍会窜场的 **全部 6 颗 P0/P1 真凶**（含底包自带的定点寻路 `Battle::mMeshMap` 替代方案）。
2. **包 1 联机核心复查（0 P0, 2 P1, 2 P2）**：
   `wemoba-lan/audits/review-pkg1-lockstep-and-battle.md`
3. **包 1 选人/服务端 + 包 2 全面屏/安卓 17 复查（0 P0, 6 P1, 3 P2）**：
   `wemoba-lan/audits/review-pkg1-pkg2-ui-server-a17.md`
4. **前期已完成基线审计（备查）**：
   - `wemoba-lan/audits/audit-p0-multiplayer-feels-like-bots.md`（包 1 已合入）
   - `wemoba-lan/audits/audit-target-switch-bug.md`（包 1 已合入）
   - `wemoba-lan/audits/audit-android17-and-fullscreen.md`（包 2 已合入）
   - `wemoba-lan/audits/review-v1-server-and-heroes-plan.md`（全英雄 `Batch H1..H4` 蓝图）
   - `wemoba-lan/audits/audit-offline-custom-room-b.md`（离线自定义人机房间方案 B）
   - `wemoba-lan/audits/audit-smart-ai-v2.md`（智能人机 AI v2）
   - `wemoba-lan/docs/TODO-ROADMAP.md`

---

## 3. 下一阶段最高优先级执行清单（按顺序拆分小任务逐个落地）

### 阶段 A：联机 0 分叉终极根治 + 用户刚拍板的联机体验项（下一版核心）
按 `audit-official-apk-pvp-lockstep.md` 第 4.2 节与两路复查报告，拆成 **4~5 个互不冲突的小而精任务（每单 3~8 分钟）** 逐个落地：

1. **【P0-1 寻路与位移彻底去渲染帧化】**
   - 联机态切断 `Moba.Move.AMAgentByMesh`（Unity C++ `NavMeshAgent`）按渲染 FPS / 追帧冻结反写 `LogicTransform`，改用底包自带 **`Battle::mMeshMap`（`MeshMapMgr`）定点整数折线寻路 + 逻辑帧 `1/15s` 固定步长推进**；
   - 同步修复 `Moba.Skill.LockMoveDir::OnFrameUpdate` 去除 `NavMeshAgent` + `Time.deltaTime` 依赖。
2. **【P0-2 ~ P0-5 其余 4 处确定性封口 + 泉水串目标 HUD 修复】**
   - 拦截 `SkillManager::OnCastSkill` 中通用治疗/加血技能 `realSkillID == 99901`（`SkillJiaXue()`），纳入标准帧同步输入广播（消灭“谁点治疗谁分叉”）；
   - 将 `BattleRecordSystem::OnActorHit` 与 `BattlePvcMobaRecordSystem::OnActorDie` 中 20 秒击杀归属的 `UnityEngine.Time.time` 改为 `ExecutedAuthoritativeFrames / 15f` 逻辑秒；
   - 补齐 `Moba.Skill.ActorIsOwner::DoIsOwner`、`MAMI_Logic.HideController::FrameTick`（草丛隐身 `UpdateVision` 对称化）与 `EliteSkillMgr/EliteNode.mRand` 跨局重置；
   - **修复用户刚截屏实测的「在泉水显示别人锁定的敌方血条/头像」**：在 `GamePlay::SelectTarget` 与 `EnemyListCtrl::SelectTarget` 入口补 `GameUIUtil.isPlayer(actorInfo)` 守卫（远端真人只更新逻辑 `curAim`，不污染本机顶部目标血条栏与右侧锁敌头像；同时检查 `BattleActorPicker::SetTarget` 脚下红圈仅本机绘制）。
3. **【核心排错武器：每秒 1 次 64-bit `FrameStateHash` 黑匣子对账探针】**
   - 客户端每 15 逻辑帧（1 秒）将 10 个英雄的 `(posX, posZ, HP, gold, level, isDead, randCalls)` 算 64-bit 哈希上报服务端；服务端实时比对同帧所有在线客户端，首次出现分叉立即打印精确帧号、差异客户端与差异字段（实测盯到全 20 分钟 `0 DESYNC`）。
4. **【用户明确拍板的 3 项联机规则与重连体验升级】**
   - **彻底关闭真人断线 AI 托管**：服务端不再对真人槽触发 `auto_ai_takeover`（真人断线停在原地等待重连，绝不让 AI 接管；仅开局补位人机槽跑 AI）；
   - **大幅放宽开局加载超时**：服务端 `LOAD_TIMEOUT_MS` 从 `40s` 放宽至 `90s~120s`（只要全员在线就耐心等慢机加载完再全员同第 1 帧开跑）；
   - **复用官方自带断线重连流程 + 加载期自动重连补发 `BATTLE_LOADED`**：不另造野鸡按钮，把官方自带重连弹窗/事件接入 `WemobaLanSession`（加载期断网/卡死自动重连补握手，局内断连可重连追帧）。
5. **【两路复查揪出的 8 项 P1 收口】**
   - 复查 1（2 项）：`BattleTimer` 首帧 `_elapsedSec < 0` 提前触发 `GO()`；`14.0s` 兜底退大厅死代码修复。
   - 复查 2（6 项）：换边/加房/强开局同队防重补齐；同点被拒 3D 舞台回滚；弱网积压重传 `REPLAY_RESP` 误触发 `SYNC LOST` 熔断修复；断网投降点继续保留 pending `END_MATCH_REQ`；跨模式复用 `UI_PVPHeroSelect` 召唤师第 2 槽与单机残留聊天 UI 清理；包 2 软键盘/切后台后重新恢复沉浸全屏 + 补刷 `MainMenuCtrl`/`RankMainUICtrl`/`LoginCtrl`。

### 阶段 B：延后排期的新特性（等阶段 A 真机验证全对局 `0 DESYNC` 后再合入）
1. 全英雄技能修复（`Batch H1 -> H2 -> H3 -> H4`，含 `#90 吞神童子`，按 `review-v1-server-and-heroes-plan.md`）；
2. 离线自定义人机房间方案 B（`audit-offline-custom-room-b.md`）；
3. 敌方人机 AI 智能化 v2（`audit-smart-ai-v2.md`）。

---

## 4. 关键工程与 Gemini 派发纪律（必须遵守）

1. **派发给本机 Gemini App（`gemini-app-run`）必须小而精**：
   - 使用 `--allow-folder-menu` 开新对话，每单只给 **1 个聚焦目标（1~3 个文件）**，明确写死“**审计报告已给精确方案，禁止重新全量反汇编，5~10 分钟内必须落盘**”；严禁再发 8 合 1 巨无霸任务。
2. **Unity 4.7.1f1 Mono 2.0 静态门禁红线（`build.sh` 5 道门禁）**：
   - `0` warnings (`-warnaserror`)、`0` `.NET 4.x` / `System.Core` / LINQ、`0` `OnGUI(`、`0` 跨模块与 `WemobaLanRuntime.dll` 内部泛型 `MethodSpec`（JNI 必须纯非泛型）、全部提升非 `[SerializeField]` 字段必须带 `IsNotSerialized`、全量 `monodis` `0 errors / 0 BROKEN`。
3. **默认禁测与安全红线**：
   - 除非用户明确要求，严禁创建/修改/运行任何测试文件；严禁读取/打印/提交 `.env*`、`*.pem`、`*.key`。
4. **分包习惯**：发版时注意保留干净对比快照，先验证再覆盖用户手机与线上服务端。
