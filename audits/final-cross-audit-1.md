# 《全民超神》终极双路交叉 Bug 核查报告（第 1 路：客户端最终版全链路深挖）

- **审计时间**：2026-12-22
- **审计模式**：严格只读（**0 处源码修改**）
- **核查对象**：
  - `wemoba-lan/client-patch/runtime/*.cs`（最新全量）
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs`（最新全量）
  - `game-adventure-v55-merged-a16.apk` 内 `assets/MapDict.txt`
- **终审总评**：**零 P0/P1 阻断 Bug，可安全发版**。上一轮发现的 `PVPRoomTipsCtrl::OnHide` 缺钩、`ApplyFeatureCArenaBotSkins` 脆弱索引写法与 `WemobaHomeBgSwitcher` 悬浮窗均已彻底闭合。本次仅记录 **2 项极低风险 P2 维护观察项**，无任何战斗闪退、卡死、状态串扰、内存泄漏或隐私泄露问题。

---

## 一、P0 / P1 结论
**零 P0/P1 阻断 Bug。**

---

## 二、逐项实证核查结果

### 2.1 房间切页、不透明底板与返回大厅闭环
| 必查项 | 文件与位置 | 核验结论 |
| :--- | :--- | :--- |
| `UIEntryMgr.Instance.Exit(true)` + `DisableInterface` | `WemobaLanNativeRoomUI.cs:296-325` | 切入 `PVPTEAM_ENTRY(29)` 前若当前页非 `0x1d`，先记录 `_originEntryFun`（`6` 或 `84`）并执行 `Exit(true)`，再兜底禁用 `PVPSelectPanel`、`MainUI`、`RankUI`，防止底层对战模式卡片透出。 |
| `__WemobaOpaqueRoomBg__` 挂载深度与零泄漏 | `WemobaLanNativeRoomUI.cs:496-550` | `_opaqueBackdropTex` 为静态单例 `2x2 RGB24`（仅创建一次，假空时自动重建），子物体通过 `panel.transform.Find(OpaqueBackdropName)` 复用，**重复进出房间零 `Texture2D` 与 `GameObject` 泄漏**；`depth = minDepth - 10` 且无 `Collider`，不遮挡 `PVPTeamPanelCtrl` 自身控件与点击。 |
| 退房返回 `PVP_BATTLE_ENTRY(6)` / `FUNMODE_ENTRY(84)` | `WemobaLanNativeRoomUI.cs:316-336` / `LanHooks.cs:117-126` | 按原版 `BackTeamQuit` 流程依次退出 `31` 与 `29`，清空 `CurrentEntryLogic` 与 `teamInfoData`，并带回 `_originPvpModeInt` 恢复对应卡片；全路径 `try/catch` 保护。 |
| 房间 → 3D 选人 → 返回/开战 → 结算全链路 | `WemobaLanNativeRoomUI.cs:370-420, 652-724` | 房主退回选人发 `summoner_skill_2 = 0` 并 `ReturnFromHeroSelectToRoomPanel()`；客机被房主带回时先置 `PickingHeroViaNativeUI = false` 再退出 `0x29`，避免 `OnHeroSelectHidden` 双重触发；客机主动返回置 `_guestDismissedHeroSelect = true` 防止强制循环拉回；开战时 `HandleMatchInit` 先置 `IsOnlineGame = true` 与 `PickingHeroViaNativeUI = false`，不误触发退回大厅。 |
| `PVPRoomTipsCtrl::OnHide` 钩子与双模式切换 | `WemobaPatcher.cs:454-462` / `LanHooks.cs:81-84` / `WemobaLanNativeRoomUI.cs:127-205` | 已补齐 `PVPRoomTipsCtrl::OnHide(1)` 前置钩子，无论玩家点取消、关闭按钮还是系统返回，关闭弹窗必然清零 `WaitingForCreateSecret = false`。输入口令与输入 6 位房间号两种模式 **100% 无状态串扰**。 |

### 2.2 纯官方 10 张首页背景冷启动轮播
| 必查项 | 文件与位置 | 核验结论 |
| :--- | :--- | :--- |
| `LoadMainUIGifConfig()` IL 栈平衡 | `WemobaPatcher.cs:755-773` | `ldnull (0→1)` → `call ResolveSavedHomeBgKey (1→1)` → `stloc (1→0)` → `ldloc (0→1)` → `brfalse origFirst (1→0)` → `ldloc (0→1)` → `ret (1→0)`，栈平衡严格闭合，无异常残留。 |
| 10 张 key 与 `assets/MapDict.txt` 匹配 | `WemobaHomeBgSwitcher.cs:15-27` & APK 实测 | `UI_BG_jgns`、`UI_BG_ydn`、`UI_BG_szs`、`UI_BG_jlns`、`UI_BG_aywz`、`UI_BG_lfe`、`UI_BG_xsm`、`UI_BG_zltj`、`UI_BG_djzs`、`UI_BG_srzs` 全部在 `assets/MapDict.txt` 中精确匹配 `1` 条（`Universal\t1`），**10/10 完整存在**。 |
| `PlayerPrefs` 首次冷启动索引越界防护 | `WemobaHomeBgSwitcher.cs:40-48` | `idx = ((idx % len) + len) % len` 数学上严格收敛于 `[0, 9]`，即使 `PlayerPrefs` 被外部写入负数也绝不越界；同一次启动内缓存 `_sessionBgKey`，避免多次调用跳帧轮换。 |
| 零 `OnGUI` / 零悬浮窗 | `WemobaHomeBgSwitcher.cs` 全文 | 已彻底删除全部 `OnGUI` 与自绘控件，首页 100% 回归官方纯净画面。 |

### 2.3 15Hz 锁步实战 & 离线单机零干扰
- **离线零干扰**：`LanHooks.cs` 所有拦截入口（`CreateBattleDriver`、`IsLeaderOverride`、`IsLocalHeroOverride`、`GodxHasCardOverride`、`ShouldBlockAISkillPoint`、商店/技能/信号拦截器、`CreateDetRandom`、`DetRangeInt`）在 `!IsOnlineGame` / `!IsOnlineRoom` 时均严格回落原版逻辑。6 个离线模式入口（`PVE1Fuc` / `PVE3Fuc` / `PVE5Fuc` / `BigPVE5Fuc` / `QualifyingMobaFuc` / `QualifyingJJCFuc`）均先调用 `EnsureOfflineModeClean()`。
- **锁步驱动安全性**：`WemobaLanLockstepDriver.cs` 对 `fps`（兜底 `15`）、`mLastInputCollection` 判空、`MySlot = 0; MyTeam = 1;` 兜底绑定、`IsExecutingFrameCmd` `finally` 复位均已闭合，未发现闪退、卡死、技能/买装/普攻失灵或不同步缺陷。
- **Socket 与协议健壮性**：`_connectGen` 代际令牌、5s 超时（Unity 2.0 兼容 `-1`）、IPv4/IPv6 回退、`_outbox`/`_inbox` 溢出保护、`OnApplicationPause` 恢复补帧、`REPLAY_RESP` 严格推进校验、`ParseJson` 安全防 NaN/Infinity/越界全部闭合。

### 2.4 隐私与字节码安全红线
- **域名/IP 隐私**：`grep` 全量复查 `wemoba-lan/client-patch/`：
  - `moba.920xingke.com` 仅出现于 `WemobaLanSession.cs:15`（默认连接常量）、`WemobaLanSocket.cs:37, 66`（连接字段赋值）、`WemobaLanSocket.cs:259`（`SanitizeError` 脱敏替换为 `"***"`）。
  - `42.194.211.103` 仅出现于 `WemobaLanSession.cs:17`（旧配置平滑迁移常量）和 `WemobaLanSocket.cs:259`（脱敏替换为 `"***"`）。
  - 所有玩家可见 `ShowToast`、`StatusMessage`、`OnGUI`、`UILabel.text` **零泄露**。
- **`IsNotSerialized` 与 IL 完整性**：`WemobaPatcher.cs:119-160, 232-270` 提权所有非 `SerializeField` 实例字段均强制标记 `IsNotSerialized = true` 并由 `--verify-notserialized` 校验；`ApplyFeatureCArenaBotSkins`（`WemobaPatcher.cs:737-741`）已修正为先缓存 `Instruction callIns = lIns[j];` 再修改操作数与插入 `Ldarg_2`，写法稳健。

---

## 三、P2 极低风险维护观察项（非阻断）

1. **[P2-01] `EnsureOpaqueRoomBackdrop` 底板尺寸未显式绑定屏幕锚点**
   - **位置**：`wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:534-540`
   - **说明**：`width = 4096, height = 2400` 固定放在 `localPosition = Vector3.zero`，在主流 16:9 及 `3192x1368` 全面屏上已足够完全铺满；仅当未来 `UI_PVPTeamPanel` 根节点出现大幅非居中偏移时，边缘才可能露缝。
   - **最小建议修复（可选）**：保持现状即可，或按需补充 `bgWidget.SetAnchor(panel.gameObject.transform.root.gameObject, 0, 0, 0, 0)`。

2. **[P2-02] `WemobaHomeBgSwitcher` 若后续需支持玩家手动选图，可挂接原版设置页**
   - **位置**：`wemoba-lan/client-patch/runtime/WemobaHomeBgSwitcher.cs:12-56`
   - **说明**：当前纯冷启动自动轮播零 UI 侵入、最稳妥；无任何 Bug。若未来有需求，可在 `SystemSetingsCtrl` 内复用原生控件增加循环切换项。
