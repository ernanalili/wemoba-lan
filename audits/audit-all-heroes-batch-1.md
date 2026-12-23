# 全英雄技能与机制全面巡检报告（第 1/4 批）

## 0. 分片范围与可玩英雄基线

- **解包基线**：`game-adventure-v55-merged-a16.apk`（`Tdr.bytes` 共 190 张表、`skillflow.bytes` 共 2,108 个技能流 XML、`Assembly-CSharp.dll` + `wemoba-lan/client-patch/` 只读交叉复核）。
- **总可玩英雄数**：**`N = 73`**（`HeroDesc` 总行数 `101`，剔除 `bHeroState == 2` 且无 `H_R_<wID>_*.bytes` 立绘包的 28 个测试/怪物/废案条目后，`HeroDesc.bHeroState == 0` ∩ `HeroCache::HasRosterPortrait` ∩ `assets/Res/H_R_<wID>_*.bytes` 三重校验 100% 吻合，严格按 `HeroDesc.wID` 升序排列为 `all_heroes[0..72]`）。
- **本批次切片（第 1/4 批）**：`start = floor((1 - 1) * 73 / 4) = 0`，`end = floor(1 * 73 / 4) = 18`，即 `all_heroes[0:18]`（共 **18** 位英雄，`wID 22..44`）：
  `[(22, 极光女神), (23, 玉面剑魔), (27, 地精之神), (28, 精灵女神), (29, 冥王), (30, 沙漠死神), (33, 暗影舞者), (34, 兽人之神), (35, 狂暴泰坦), (36, 睡眠之神), (37, 众神之王), (38, 斗战神), (39, 风暴天使), (40, 功夫之神), (41, 圣战神), (42, 小爱神), (43, 水之天使), (44, 邪火神)]`

## 1. 批次总览表

| 序号 | `wID` | 英雄名称 | 定位 (`bType`) | 是否有问题 | 最高严重度 | 核心结论摘要 |
| :---: | :---: | :--- | :--- | :---: | :---: | :--- |
| 1 | `22` | 极光女神（菲欧娜） | 法师 (`3`) | 否 | **正常** | 技能成长、冰冻控制、XML 节点与联机逻辑全部正常 |
| 2 | `23` | 玉面剑魔（刃闪） | 战士 (`2`) | 否 | **正常** | 全 AD 成长与 `刃闪诡术` 分身帧同步请求 (`SkillHeroCloneRequest`) 全部正常 |
| 3 | `27` | 地精之神（皮奇） | 法师 (`3`) | **是** | **P1** | 被动强化普攻 50% 分支可取消后摇无限连发炸弹；纯法师被动误配物理伤害 `bDmgType=0` |
| 4 | `28` | 精灵女神（狄安娜） | 战士/射手 (`2`) | **是** | **P1** | 皮肤 `10283` 缺 `H_R_/H_T_` 资源包却被客户端补丁选入随机皮肤池；二技能 `月光之箭` 误开技能暴击 (`P2`) |
| 5 | `29` | 冥王（哈迪斯） | 法师 (`3`) | 否 | **正常** | 双锁链吸血、二段位移 `返回`、大招禁锢与克隆结算全部正常 |
| 6 | `30` | 沙漠死神（黑风暴） | 法师 (`3`) | **是** | **P2** | 二技能秒伤 `流沙 (1301000..04)` 表头 `bDamageType=1` 与实际真伤 `SET_HURT.bDmgType=2` 撕裂 |
| 7 | `33` | 暗影舞者（天舞） | 战士/刺客 (`2`) | **是** | **P1** | `窒息之刃` 公式覆盖导致 100% 无视物穿且负甲除零、`涂毒` 实为真伤；大招 `<Transparent timeLen="0">` 除零 + 瞬移后背对目标 (`P2`)；克隆局毒层互抢 (`P2`) |
| 8 | `34` | 兽人之神（欧克） | 肉盾 (`1`) | **是** | **P2** | `旋转反击 (1340500..04)` 与 PVE 大招 `1340300` 表头 `bDamageType=1` 与实际物理伤害 `bDmgType=0` 撕裂 |
| 9 | `35` | 狂暴泰坦（咆哮之角） | 战士 (`2`) | **是** | **P1** | 普攻 `点敌人 (1350000/01)` 公式将 `撕裂` 额外物理伤害拼在 `hit.dmg` 后，100% 无视护甲且打龙无上限；1/2 技能表头 `bDamageType=1` 撕裂 (`P2`) |
| 10 | `36` | 睡眠之神（邦妮） | 辅助 (`4`) | 否 | **正常** | 永久回血被动 `兔兔吃草`、唤醒睡眠与兔形态技能闭环全部正常 |
| 11 | `37` | 众神之王（宙斯） | 法师 (`3`) | **是** | **P1** | PVP 被动 `静电场 (1371001)` 公式覆盖 `CalcHitValue()`，6% 当前生命魔法伤害 100% 无视魔抗/魔免且对龙无上限 |
| 12 | `38` | 斗战神（孙悟空） | 战士 (`2`) | **是** | **P2** | `筋斗云 (1380200..04)` 与 `棍影千叠 (1381020..22)` 表头 `bDamageType=1` 与实际物理伤害 `bDmgType=0` 撕裂（`65500` 皮肤劫持已被补丁干净剥离） |
| 13 | `39` | 风暴天使（拉斐尔） | 辅助 (`4`) | **是** | **P1** | 皮肤 `10391` 缺 `H_R_/H_T_` 包却被客户端补丁选入随机池；皮肤 `10392/10393` 缺失大招 Buff XML `h_fengbao_skilla03_buff01_pifu02/03`，丢失 `ActorFace` 权威强制转向与受控飘字 |
| 14 | `40` | 功夫之神（阿宝） | 战士 (`2`) | **是** | **P1** | 大招 `天罡地裂 (1400300..02)` 第 2、3 掌物理加成误填进 `iMagicCoe` 列，蒸发 **156% AD**（PVE 214.5% AD）；1/3 技能表头 `bDamageType=1` 撕裂 (`P2`) |
| 15 | `41` | 圣战神（凯文） | 肉盾 (`1`) | **是** | **P2** | `圣盾打击` 伤害子技能 `1411001..04` 四级基础伤害锁死 `10 + 50% AD` 无成长；`旋风斩 (1411010..14)` 每跳误开物理技能暴击 |
| 16 | `42` | 小爱神（丘比特） | 法师 (`3`) | 否 | **正常** | 爱心充能 `CupidBuff`、隐形爱心陷阱召唤与被动毒伤成长全部正常 |
| 17 | `43` | 水之天使（温妮） | 辅助 (`4`) | 否 | **正常** | 治疗、护盾、水泡控制与大招范围回复全部正常 |
| 18 | `44` | 邪火神（洛基） | 法师 (`3`) | **是** | **P1** | 被动 `灼热火焰 (1441000/01)` 公式覆盖 `CalcHitValue()`，每秒最大生命魔法灼烧 100% 无视魔抗/魔免且打龙无上限 |

> **本批统计**：共 **18** 位英雄，其中 **P0：0 位**，**P1：8 位**（`#27, #28, #33, #35, #37, #39, #40, #44`），**P2：4 位**（`#30, #34, #38, #41`），**完全正常：6 位**（`#22, #23, #29, #36, #42, #43`）。

## 2. P0 / P1 重点缺陷详情（含同源及 P2 实锤项）

### 2.1 `[P1]` `#40 功夫之神（阿宝）`：大招 `天罡地裂` 第二、三掌物理系数填错列，蒸发 156% AD 核心爆发
- **涉及 ID**：`SkillDesc[1400300]`（PVE）、`SkillDesc[1400301]`（PVP Lv1）、`SkillDesc[1400302]`（PVP Lv2）及其 `aiExtraPhase` 阶段 `SkillPhase[140032, 140033, 140034, 140035, 140036, 140037]`。
- **表字段实锤证据**：
  - 技能文案 `szDesc` 明确声明：`"拍击地面，第一掌、第二掌造成物理伤害和减速，第三掌造成物理伤害，对手被击飞并造成晕眩，大招施放期间处于霸体状态"`，且三掌的 `SET_HURT.bDmgType` 全部为 `0`（物理伤害）。
  - **第一掌**（`stDefaultPhase`）：PVP `aiParam=[20000, 150/250, 0, 0, 0]`，`iPhyCoe=6000`（60% AD；PVE `8250`），`iMagicCoe=0`。
  - **第二掌**（`Phase 140034` Lv1 / `140036` Lv2 / `140032` PVE）：PVP `aiParam=[15000, 180/300, 0, 0, 0]`，**`iPhyCoe=0`，`iMagicCoe=7200`**（PVE `iPhyCoe=0, iMagicCoe=9900`）。
  - **第三掌**（`Phase 140035` Lv1 / `140037` Lv2 / `140033` PVE）：PVP `aiParam=[18000, 210/350, 0, 0, 0]`，**`iPhyCoe=0`，`iMagicCoe=8400`**（PVE `iPhyCoe=0, iMagicCoe=11550`）。
  - **交叉验证**：三掌基础伤害严格呈 `1.0 : 1.2 : 1.4` 递增（Lv1 `150 : 180 : 210`、Lv2 `250 : 300 : 350`），系数同样严格呈 `1.0 : 1.2 : 1.4` 递增（PVP `6000 : 7200 : 8400`、PVE `8250 : 9900 : 11550`），100% 证实策划填表时将第 2、3 掌的 `iPhyCoe` 错填进了右侧紧邻字段 `iMagicCoe`。
- **实战影响**：阿宝定位为 `bType=2` 物理战士（默认匹配物攻/护甲穿透宝石与全 AD 半肉出装，`EN_ATTR_SKILL_EFFECT == 0`），导致大招伤害最高、带击飞终结的后两掌在实战中 **0% AD 加成**，每次开大平白蒸发 **72% + 84% = 156% 额外物理攻击加成**（PVE 蒸发 **214.5% AD**）。此外 `1400100..104 (退步崩拳)` 与 `1400300..302` 的表头 `bDamageType=1`（法术）与 `SET_HURT.bDmgType=0`（物理）撕裂（`[P2]`，死亡回放误标为法术伤害）。
- **最小修复建议**：运行时表加载后（或 `ResDB` 热修钩子）将 `SkillPhase[140032..140037]` 首条 `SET_HURT` 的 `iMagicCoe` 原值迁回 `iPhyCoe` 并将 `iMagicCoe` 归零；同步将 `SkillDesc[1400100..104, 1400300..302].bDamageType` 修正为 `2`（物理表头枚举值，对齐其他物理技能）。

### 2.2 `[P1]` `#27 地精之神（皮奇）`：被动强化普攻 `皮奇的玩笑` 50% 分支可取消后摇无限多发 + 纯法师误配物理伤害
- **涉及 ID**：`SkillDesc[1273000]`（PVE 强化普攻）、`SkillDesc[1273001]`（PVP 强化普攻）、`SkillPhase[127300, 127301]`（3.0m 范围溅射）、`BuffDesc[127200..127203]`、XML `H_dijingzhishen_Attack02_fire.bin`。
- **XML / IL / 表字段实锤证据**：
  1. **50% 取消后摇卡无限炸弹**：`Buff 127201` (PVE) / `127203` (PVP) 将普攻替换为 `EN_ATTR_NORMAL_VARIANT(59) = 1`（`1273000/1273001`），其移除条件仅为 `BR_QianYao_Finish(12)`（前摇结束）与 `BR_Death(3)`；外层周期 `Buff 127200/127202` 在施放技能 `BETT_SkillCasting(6)` 时仅执行 `bType=92 (BET_RESET_PERIOD_EFFECT)` 重置 5 秒计时器，**不会清除已挂在身上的 `127201/127203`**。
  2. 在 `H_dijingzhishen_Attack02_fire.bin` 中，`StartNode(0) -> RandomSelect(11, randomCount=2)` 按 50%/50% 随机走两条动作分支：
     - 分支 A `<NormalAttack ID="5" mAnimateName="attack01">`：`mWaitTimeDamage="2500"`，`mWaitTimeQianYao="2500"`（同帧完成，正常消耗 Buff）；
     - 分支 B `<NormalAttack ID="10" mAnimateName="attack02">`：`bDynamicQianyao` 缺省为 `false`，且 **`mWaitTimeDamage="2000"`（0.20s，15Hz 第 3 逻辑帧通过 `mDamageOut -> SpeedEffect(6)` 射出炸弹弹道）早于 `mWaitTimeQianYao="2500"`（0.25s，第 4 逻辑帧才触发 `LogicEnterQiaoYao()`）**。
     - 反编译 `Moba.Skill.SNAttack::LogicEnterFinish() @ IL_0000..IL_0011` 可见：仅当 `bDynamicQianyao == true` 时结束节点才会补调 `LogicEnterQiaoYao()`。因此在抽中 `attack02` 分支（50% 概率）的第 3 帧炸弹飞出瞬间，玩家秒接 1/2/大招取消普攻（或被控打断），`LogicEnterQiaoYao()` 永不执行，`Buff 127203` 不被移除，一发被动可连续白嫖多发范围高伤炸弹。
  3. **纯法师被动误配物理减免**：皮奇为纯 AP 法师（`bType=3`，全技能魔法伤害，配法强/法穿/法术吸血宝石），但 `1273000/1273001` 主目标与 `SkillPhase 127300/127301` 溅射均配为 `SET_HURT.bDmgType=0`（物理伤害，`25 + 100% AD + 25% AP`），实战按敌方**护甲**而非魔抗结算，完全吃不到皮奇自身的法术穿透与法术吸血。
- **最小修复建议**：将 `H_dijingzhishen_Attack02_fire` 中 `<NormalAttack ID="10">` 的 `mWaitTimeQianYao` 对齐为 `2000`（或开启 `bDynamicQianyao="True"`）；若做平衡性修正，可将 `1273000/1273001` 及其溅射 Phase 的 `bDmgType` 改为 `1`（法术伤害）以匹配法师法穿体系。

### 2.3 `[P1]` `#28 精灵女神（10283）` 与 `#39 风暴天使（10391 / 10392 / 10393）`：APK 缺失皮肤立绘包被客户端随机池选中 + 皮肤 Buff XML 缺失吞掉大招强制转向
- **涉及 ID**：
  - 缺失立绘包皮肤：`HeroSkinDesc[10283]`（`黄金精灵 狄安娜`，`wHeroID=28`）、`HeroSkinDesc[10391]`（`风暴天使 拉斐尔`，`wHeroID=39`）；
  - 缺失 Buff 技能流皮肤：`HeroSkinDesc[10392]`（甜心女仆）、`HeroSkinDesc[10393]`（圣洁之翼）在 `SkinBuffReplaceDesc` 中的 `Buff 139031 / 139032`。
- **APK 资产 / 补丁源码 / IL 实锤证据**：
  1. **补丁兼容缺口（维度 7 & 8 联动实锤）**：`10283` 与 `10391` 均登记在各自 `HeroDesc.astSkinList` 且在 `HeroSkinDesc` 中有表项，但在 `game-adventure-v55-merged-a16.apk` 的 `assets/Res/` 下**完全不存在** `H_R_28_10283.bytes`、`H_T_28_10283.bytes`、`H_R_39_10391.bytes`、`H_T_39_10391.bytes`。服务端 `wemoba-lan/server/src/hero_roster.ts` 已将其剔除（`#28` 仅留 `[10281, 10282]`，`#39` 仅留 `[10392, 10393]`），**但客户端补丁 `WemobaLanDetRandom.cs:301-372` 的 `IsValidSkinForHero` 与 `ResolveHeroSkins` 仅判断 `HeroSkinMgr.GetSkinDesc(skinId) != null`**。导致联机随机槽位 (`ResolveDeterministicSlotSkin`) 与离线人机 (`PickRandomNonDefaultBotSkin`) 仍会抽中 `10283` 和 `10391`，触发加载界面 `LoadingArtwork` 读取 `H_R_` 失败出现空白/黑卡。
  2. **风暴天使 `10392/10393` 大招 Buff XML 丢失导致控制逻辑缩水**：
     - 原皮大招 `飓风之眼` 核心拉扯控制 `Buff 139031` / `139032` 的 `szAction` 为 `skillflow/Hero/fengbao/h_fengbao_skilla03_buff01`，其 XML 内含 `<ActorFace ID="1" mActorName="Target" mLookName="Attacker" bBackTo="True" />`；反编译 `Moba.Skill.ActorFace::DoFace() @ IL_000c..IL_0022` 确认该节点直接调用权威逻辑移动组件 `MAMI_Logic.LogicMovement::TurnTo(mLookPos)` 强制将受击敌人扭转为背对拉斐尔。
     - `SkinBuffReplaceDesc` 将 `iSkinID=10392` 和 `10393` 下的 `iBuffID=139031, 139032` 分别映射到 `skillflow/Hero/fengbao/h_fengbao_skilla03_buff01_pifu02` 与 `_pifu03`，**这两个文件在 `skillflow.bytes`（2,108 个 XML）中根本不存在**！
     - 反编译 `ActorDisplayCtrl::GetReplaceSkinBuffActionPath @ IL_0015..IL_0027` 与 `MAMI_Logic.Buff::PlayBuffFlow() @ IL_0024..IL_012f` 证实：替换路径不做存在性校验直接传入 `ParseAndPlaySkillFlowByLowerName`，返回无效 `SkillFlowHandle`（`playingFlow.IsValid() == false`），不仅使 **`ActorFace` 强制背对转向逻辑彻底失效**，还因走了非空 `szAction` 分支且 `IsValid() == false` 而**跳过了 `Messenger.Broadcast("ShowBuffType", ...)` 头顶受控状态提示**（注：联机双端使用相同 `ResolvedSkinId` 故不会帧同步分叉，但穿戴女仆/圣洁之翼皮肤实战控制能力弱于原皮）。
- **最小修复建议**：
  1. 在 `WemobaLanDetRandom` 的 `IsValidSkinForHero` / `ResolveHeroSkins` / `GetOrBuildOwnedNonDefaultSkinsMap` 中拉黑无立绘包的 `10283` 与 `10391`（或统一校验 `H_R_<heroId>_<skinId>` 资源存在性，与服务端 `hero_roster.ts` 严格对齐）；
  2. 在 `ActorDisplayCtrl::GetReplaceSkinBuffActionPath`（或 `ParseAndPlaySkillFlowByLowerName` 回退钩子）中：当皮肤替换 Buff XML 在 `SkillFlowMgr` 中不存在时，自动回退至原皮 `BuffDesc.szAction` (`h_fengbao_skilla03_buff01`)。

### 2.4 `[P1]` `#33 暗影舞者（天舞）`、`#35 狂暴泰坦`、`#37 众神之王`、`#44 邪火神`：`szEffectFormula` 覆盖 `DamageCalculator::CalcHitValue()` 导致护甲/魔抗/穿透体系失效与打龙无上限
- **引擎共性根因（反编译实锤）**：
  - `Moba.Skill.DoHurtEffect::CalcHitValue() @ IL_0003..IL_008B` 先调用 `DamageCalculator::CalcHitValue()` 完成基础伤害、暴击、增减伤、护甲/魔抗减免（含固定穿透/百分比穿透及负抗性保护）与魔免判定，将结果写入局部变量 `V_0`（同时赋给 `hit.dmg`）；随后只要 `skillEffect.szFormula.Length > 0`，就在 **`IL_0085..IL_008B` 用 `RPN::Evaluate()` 的返回值直接覆盖 `V_0`**，后续仅乘一次 PVE 系数 `DoPVCDamageMultiplier` 即直接扣血！
- **本批次受此引擎陷阱重创的 4 位英雄明细**：
  1. **`#33 暗影舞者` — 一技能 `窒息之刃` (`1330100..1330104`) & 被动 `涂毒` (`1331001, 1331002`) `[P1]`**：
     - `窒息之刃` PVP 公式：`(att.EN_ATTR_ATK *61/100+120..300)*(10-skill.hitnum)/10*100/(tar.EN_ATTR_ARMOR+100)`。手工硬写 `100/(tar.EN_ATTR_ARMOR+100)` 导致天舞自身的**固定护甲穿透 (`EN_ATTR_ARMOR_PIERCE`) 与百分比护甲穿透 (`EN_ATTR_ARMOR_PIERCE_RATE`) 100% 失效**（战士穿透宝石与破甲装对主消耗技能零收益），无视双方物理增减伤属性，且无负护甲下限保护（目标被减甲至 `-100` 时触发整数除零异常，`< -100` 时打出负伤害）。
     - 被动 `涂毒` 秒伤 `1331001` (`tar.aywzpoisonlayercnt*5+att.EN_ATTR_ATK/25`) 与 4 层爆发 `1331002` (`30+att.EN_ATTR_ATK*30/100*tar.aywzpoisonlayercnt`)：文案写明造成**物理伤害**（`SET_HURT.bDmgType=0`），却未写任何护甲项直接覆盖 `V_0`，**实战变成 100% 无视护甲的真实伤害**；同时表头 `bDamageType=1`（法术）使死亡回放误标为法术伤害。
  2. **`#35 狂暴泰坦` — 普攻 `点敌人` (`1350000` PVE / `1350001` PVP) 附带 `撕裂` 被动伤害 `[P1]`**：
     - PVP 公式：`hit.dmg+att.Sp1*att.sp3+att.Sp1*tar.EN_ATTR_HP/100`（经反编译 `RPN::Parse @ IL_0001` 确认表达式整体 `ToLower()`，故 `att.Sp1` 可正常读取攻击者 `sp1` 撕裂层数 `1..5`；且 `AttackTheOneDmgBuffLocal` 存于泰坦自身，克隆模式无串层）。
     - 但因附加项拼在已算完护甲的 `hit.dmg` 之外，每层 `12/18/24/30 + 1% 目标当前生命`（满 5 层每次普攻附加 **`150 + 5% 目标当前生命`**）**100% 绕过目标护甲减免**，直接等价于无视护甲的百分比真伤，且攻击大小龙/Boss 无任何单次伤害上限。
  3. **`#37 众神之王（宙斯）` — PVP 被动 `静电场` (`1371001`) `[P1]`**：
     - 文案写明 `"使用任何技能，都会触发静电场对附近10m内的所有敌方单位造成当前生命值6%(PVP)的魔法伤害"`（`bDamageType=1, SET_HURT.bDmgType=1`），但 `szEffectFormula = 'tar.EN_ATTR_HP*600/10000'` 直接覆盖 `V_0`，**100% 无视目标魔抗 (`EN_ATTR_MAGIC_DEF`)、法术减伤与 `noMagicHurt` 魔免状态**，实为 10m 瞬发 6% 当前生命真实伤害，且波及大小龙时无野怪上限。
  4. **`#44 邪火神（洛基）` — 被动 `灼热火焰` (`1441000` PVE / `1441001` PVP) `[P1]`**：
     - `bDamageType=1, SET_HURT.bDmgType=1`（魔法伤害），表内甚至填了被公式作废的 `aiParam=[12000, 30, 0, 0, 0]`，实际由 `szEffectFormula = 'tar.EN_ATTR_MAX_HP/100+10'`（PVP 每秒 `1% 最大生命 + 10`，持续 3 秒共 `3% 最大生命 + 30`；PVE `tar.EN_ATTR_MAX_HP/50+10`）覆盖 `V_0`，**100% 无视魔抗、法术减伤与魔免**，且灼烧大小龙无上限。
- **最小修复建议**：
  - `#33 窒息之刃`：改为复用 `hit.dmg * (10 - skill.hitnum) / 10`（将基础伤害 `120..300` 与 `iPhyCoe=6100` 填回标准表字段，天然吃全套物穿与负甲保护）；`#33 涂毒`、`#35 撕裂附伤`、`#37 静电场`、`#44 灼热火焰`：在公式结果上乘回 `DamageCalculator` 导出的标准 `ArmorCoe()` / `MagicArmorCoe()`（并对非英雄 Boss 单位加百分比伤封顶，或保持原味仅在平衡补丁开关下修正抗性减免）。

### 2.5 `[P2]` `#33 暗影舞者（天舞）`：大招 `瞬闪` 透明节点除零 (`NaN/-Infinity`)、瞬移后背对目标 & 克隆模式毒层互抢
- **涉及 ID**：`SkillDesc[1330300..1330302]`（`H_anyingwuzhe_skilla03_fire.bin`）、`BuffDesc[133001, 133002]`（`MAMI_Logic.LayerAddbuff`）。
- **XML / IL 实锤证据**：
  1. **透明节点除零与提前失效**（吞神童子大招 Bug 的原始模板）：`H_anyingwuzhe_skilla03_fire.bin` 中 `<Transparent ID="2" timeLen="0" startValue="1" endValue="0">` 在 `Transparent::OnStart @ IL_007f..IL_009b` 计算 `(0f - 1f) / 0f = -Infinity`；同帧渲染 `fTimePassed == 0f` 时 `1f + (-Infinity * 0f) = NaN`（`Mathf.Clamp(NaN, 0f, 1f)` 仍返回 `NaN` 污染材质透明度轨），且第 1 个逻辑帧（`0.066s`）即触发 `OnEnd` 移除 `track=1321`，早于 `0.10s` 的瞬移节点。
  2. **瞬移至敌方身后却脸朝外背对敌人**：`<GetPositionRoleToward ID="9" deltaDist="20000" posName="backPos" frontOfHit="False" backOfHit="True" rotToHit="True" />` 连向 `<TeleportNode ID="8" mDestName="backPos" setRot="True" />`。反编译 `GetPositionRoleToward::OnStart @ IL_0060..IL_00e1` 证实 C# 类根本没有 `rotToHit` 字段，当 `frontOfHit == false` 时将 `backPos.faceToD4` 设为 `-target.faceToD4`（背离敌人后背向外），`TeleportNode(setRot=True)` 照单全收，导致天舞瞬移落地瞬间背对目标，全靠后续 `ActorAutoNormalAttack(10)` 强行扭头补救。
  3. **克隆模式 (`1914`) / 镜像局毒层互抢**：反编译 `MAMI_Logic.LayerAddbuff @ IL_007b..IL_00b8` 确认 `Buff 133001` 在受击目标 `BattleActor.aywzpoisonlayercnt` 上读写固定名称变量且共用单一 `Buff 133002` (`bOverlayType=1` 仅刷新时间)。多名暗影舞者攻击同一目标时毒层互相覆盖、`1331001` 秒伤只按首个挂毒者的攻击力结算，任意一人打出第 4 层爆发后会将所有暗影舞者在该目标上的毒层重置为 1（双端确定性一致，无帧同步 Desync）。
- **最小修复建议**：`H_anyingwuzhe_skilla03_fire` 中将 `<Transparent ID="2">` 的 `timeLen` 改为 `1000` 并把 `<TeleportNode ID="8">` 改为 `setRot="False"` 后接 `<ActorFace mActorName="Attacker" mLookName="Target" bBackTo="False" />`。

### 2.6 `[P2]` 其他已实锤的数值成长、异常暴击与表头类型撕裂汇总
1. **`#28 精灵女神` — 二技能 `月光之箭` (`1280100..1280104`) 远程物理技能误开暴击**：
   - 对比一技能 `散射之灵` (`iCriCoe=1` 禁暴击)，`月光之箭` (`116% AD + 45..135`，文案无任何暴击描述) 的 `SET_HURT` 配为 `bDmgType=0, iCriCoe=0`，在 `DamageCalculator::CalcHitValue @ IL_0015..IL_0061` 完整继承英雄普攻暴击率与暴击伤害，后期单箭可随机暴击打出 **232%+ AD**。建议确认是否将 `iCriCoe` 设为 `1`。
2. **`#41 圣战神（凯文）` — 一技能 `圣盾打击` 伤害子技能 `1411001..1411004` 四级零成长 + 二技能 `旋风斩` (`1411010..1411014`) 误开暴击**：
   - `Buff 141021..141024`（`AddBuffAndDmgOneShot`）按 Lv1..Lv4 分别调用独立子技能 `1411001..1411004`（沉默时长 `1.25s -> 2.00s` 正常成长），但 4 个子技能的 `SET_HURT` 完全一致：`aiParam=[12000, 10, 0, 0, 0]`、`iPhyCoe=5000`（永远只有 `10 + 50% AD`，4 个等级表项形同虚设）。
   - 二技能持续伤害子技能 `旋风斩 (1411010..1411014)` 配为 `bDmgType=0, iCriCoe=0`，每跳 `35% AD + 30..75` 均可触发 200%+ 物理暴击（文案无暴击说明）。
3. **死亡回放表头 `SkillDesc.bDamageType` 与实际扣血 `SET_HURT.bDmgType` 撕裂清单（共 6 位英雄）**：
   - `#30 沙漠死神`：`1301000..1301004 (流沙)` 表头 `bDamageType=1`（法术）≠ `SET_HURT.bDmgType=2`（真实伤害，文案为真实伤害）；
   - `#33 暗影舞者`：`1331001, 1331002 (涂毒)` 表头 `bDamageType=1` ≠ `bDmgType=0`；
   - `#34 兽人之神`：`1340300 (PVE 巨斧斩杀)`、`1340500..1340504 (旋转反击)` 表头 `bDamageType=1` ≠ `bDmgType=0`；
   - `#35 狂暴泰坦`：`1350100..1350104 (扑击)`、`1350200..1350204 (撕裂)` 表头 `bDamageType=1` ≠ `bDmgType=0`；
   - `#38 斗战神`：`1380200..1380204 (筋斗云)`、`1381020..1381022 (棍影千叠)` 表头 `bDamageType=1` ≠ `bDmgType=0`；
   - `#40 功夫之神`：`1400100..1400104 (退步崩拳)`、`1400300..1400302 (天罡地裂)` 表头 `bDamageType=1` ≠ `bDmgType=0`。

## 3. 确认正常英雄一行速览 & 维度 7/8 全局核查结论

### 3.1 确认正常英雄（经第 2 轮反汇编与 XML 逐节点去伪，零缺陷）
- **`#22 极光女神（菲欧娜）`**：被动光环与 1/2/3 全 AP 技能系数、冰冻移除条件、XML 节点及皮肤 `10221/10222` 全部正常。
- **`#23 玉面剑魔（刃闪）`**：全 AD 技能成长正常，`刃闪诡术` 分身请求 `SkillHeroCloneRequest` 绑定 `flowSeqId` 走帧同步确定性生成，无联机 Desync。
- **`#29 冥王（哈迪斯）`**：一技能 `1291003/05/07/09` 与大招 `1291004/06` 奇偶 ID 双锁链成长严密，`返回 (1290401..04)` 二段位移状态清理完整。
- **`#36 睡眠之神（邦妮）`**：永久回血被动 `兔兔吃草 (Buff 136000/136002)`、睡眠受击唤醒及大招形态切换闭环完全正常。
- **`#42 小爱神（丘比特）`**：`CupidBuff` 爱心充能存于自身 `BattleActor`、隐形爱心陷阱 `4145..4147` 触发 `RemoveOwnerBuff(68)` 自毁及被动毒伤成长全部正常。
- **`#43 水之天使（温妮）`**：全套治疗、护盾、水泡击飞与大招引导回复逻辑闭环无异常。

### 3.2 维度 7（宝石 / 推荐出装 / AI 射程）与维度 8（`client-patch` 兼容性）批次结论
- **宝石预设 (`bType`) 与AI射程**：本批 18 位英雄 `bType` 与主伤害加成 100% 匹配，无宝石预设错配；全部 18 位英雄普攻与主动技能射程差均在正常区间（最大仅 `1.5m`，无吞神童子式 `>=2.5m` 射程倒挂卡 AI 现象）。
- **推荐出装 (`PVPShopRecommendDesc`)**：本批仅 **`#41 圣战神`** 配有 18 行专属推荐装，其余 17 位英雄均为 0 行并正常回退至 `bRecommendType == bType` 通用推荐池。
- **现有补丁 (`wemoba-lan/client-patch/`) 兼容性**：
  - `WemobaPatcher.cs` 已干净剥离 `#38 斗战神` 旧 `GodxLocalSkin` 的 `65500` 皮肤劫持残留，对本批全部 18 位英雄的技能逻辑、移动转向（`InputMoveHooker` 本批无英雄使用）、帧同步确定性随机数（`RandomSelect` / `RandSeq`）**零误伤**；
  - 唯一补丁兼容缺口即为 **2.3 节**实锤的 `WemobaLanDetRandom.IsValidSkinForHero` / `ResolveHeroSkins` 未过滤缺 `H_R_/H_T_` 资源包的 `#28` 皮肤 `10283` 与 `#39` 皮肤 `10391`。
