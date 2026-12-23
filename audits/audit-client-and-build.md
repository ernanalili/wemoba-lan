# 全项目 Bug 深度审计报告（第 1 路：客户端补丁、锁步帧同步、原生房间与打包链路）

- **审计时间**：2026-12-22
- **审计范围（严格只读）**：
  - `wemoba-lan/client-patch/build.sh`
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs`、`patch_maindata.py`、`repack_apk.py`、`sign_apk.py`
  - `wemoba-lan/client-patch/runtime/*.cs`（8 个源码文件）
  - `wemoba-lan/docs/protocol-spec.md`、`native-room-spec.md`
  - 基线及产物 APK 只读 ZIP/CRC/对齐核验（`game-adventure-v54.apk`、`game-adventure-v55-merged-a16.apk`、`wemoba-lan/client-patch/out/wemoba-lan-v1-signed.apk`）
- **说明**：当前快照中 `WemobaLanNativeRoomUI.cs` 与 `WemobaLanRoomOverlay.cs` 已进入 **v2 原生 NGUI 房间架构**，而 `LanHooks.cs` 与 `WemobaPatcher.cs` 仍停留在 **v1 悬浮窗架构**，存在严重的跨文件失配。

---

## 一、P0 致命 / 编译失败 / 打包回退 / 原生链路断连

### P0-01：`LanHooks.cs` 调用已删除的 `WemobaLanRoomOverlay.OpenPanel()`，当前源码直接编译失败
- **定位**：
  - `wemoba-lan/client-patch/runtime/LanHooks.cs:36`
  - `wemoba-lan/client-patch/runtime/LanHooks.cs:61`
  - `wemoba-lan/client-patch/runtime/WemobaLanRoomOverlay.cs:1-166`
- **触发场景**：执行 `build.sh` 第 `[3/7]` 步编译 `WemobaLanRuntime.dll` 时。
- **根因分析**：v2 版 `WemobaLanRoomOverlay.cs` 已移除旧大厅悬浮窗与 `OpenPanel()` 方法，但 `LanHooks.OnClickCreateMobaTeam()` 与 `LanHooks.OnHeroSelectConfirm()` 仍调用 `WemobaLanRoomOverlay.OpenPanel()`，导致 C# 编译报错 `CS0117`。
- **最小修复代码片段**：
  ```csharp
  // LanHooks.cs: OnClickCreateMobaTeam(PVPSystemCtrl ctrl)
  public static bool OnClickCreateMobaTeam(PVPSystemCtrl ctrl)
  {
      string mode; int mapId;
      WemobaLanNativeRoomUI.ResolveModeFromSystemCtrl(ctrl, out mode, out mapId);
      WemobaLanNativeRoomUI.StartCreateRoomFlow(mode, mapId);
      return true;
  }

  // LanHooks.cs: OnHeroSelectConfirm(PVPHeroSelectCtrl ctrl)
  public static bool OnHeroSelectConfirm(PVPHeroSelectCtrl ctrl)
  {
      return WemobaLanNativeRoomUI.HandleHeroSelectConfirm(ctrl);
  }
  ```

### P0-02：`WemobaPatcher.cs` 未提权也未 Hook 任何 v2 原生房间类，整个原生建房/加房/选人链路不可达
- **定位**：
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs:111-155`（`PromoteVisibility`）
  - `wemoba-lan/client-patch/patcher/WemobaPatcher.cs:385-530`（`ApplyFeatureAHooks`）
- **触发场景**：编译 `WemobaLanRuntime.dll` 时缺少对 `PVPTeamPanelCtrl`、`PVPRoomTipsCtrl`、`PVPTeamCtrl`、`PVPPlayerItem`、`PVPHeroHeadCtrl` 私有成员的访问权限；且运行时点击「加入房间 / 5v5 大地图建房 / 1v1·3v3 建房 / 房间开始选人 / 退出房间」全部落入原版已停服逻辑。
- **根因分析**：`PromoteVisibility` 仅提权了 `PVPSystemCtrl` 与 `PVPHeroSelectCtrl`；`ApplyFeatureAHooks` 仅 Hook 了单参 `PVPSystemCtrl::CreateMobaTeam`，未按 `docs/native-room-spec.md` 挂接 `BigCreateMobaTeam`、`ReqMobaTeam`、`Team1Fuc`、`Team3Fuc`、`DLD/Clone/Unlimt*`、`PVPRoomTipsCtrl::OnShow/EnterFuc`、`PVPTeamPanelCtrl` 系列及 `BattleServerLogicCtrl::SendTeamChgPos/SendTeamQuit`。
- **最小修复代码片段**：
  ```csharp
  // PromoteVisibility 新增类型（MakeTypeAndMembersPublic 会自动为非公有非静态非 SerializeField 字段标记 IsNotSerialized=true）
  "PVPTeamPanelCtrl",
  "PVPRoomTipsCtrl",
  "PVPTeamCtrl",
  "PVPPlayerItem",
  "PVPRoomWaitCtrl",
  "PVPHeroHeadCtrl",
  "BattleServerLogicCtrl",
  ```
  并在 `ApplyFeatureAHooks` 中补全上述全部入口转发至 `LanHooks` 的非泛型静态跳板。

### P0-03：`build.sh` 遗漏固化 V54 `assets/bin/Data/sharedassets4.assets.split0` 与 `split1`
- **定位**：
  - `wemoba-lan/client-patch/build.sh:50-51`（解压步骤）
  - `wemoba-lan/client-patch/build.sh:164-170`（`repack_apk.py` 调用）
  - `wemoba-lan/client-patch/build.sh:180-198`（Gate 3 校验）
- **触发场景**：任意一次重新执行 `build.sh` 重新打包时。
- **实测证据（只读 ZIP CRC 核验）**：
  - `game-adventure-v54.apk`：`sharedassets4.assets.split0` CRC=`9f78a752`，`split1` CRC=`49b4fb30`
  - `game-adventure-v55-merged-a16.apk`：`sharedassets4.assets.split0` CRC=`5018553c`，`split1` CRC=`fdeeeacb`
  - 现存 `out/wemoba-lan-v1-signed.apk` 内为 V54 CRC（说明此前被外部手动/旧脚本打入），但 `build.sh` 本身完全没有提取或替换这两个文件。
- **根因分析**：`build.sh` 仅替换了 `assets/Res/HDScenes.unity3d`，未同步替换 V54 首页/背景资源 `sharedassets4.assets.split0/split1`，重跑构建会静默回退为 V55 版本。
- **最小修复代码片段**：
  ```bash
  # [1/7] 增加提取
  unzip -q "${BASE_V54_APK}" \
    "assets/Res/HDScenes.unity3d" \
    "assets/bin/Data/sharedassets4.assets.split0" \
    "assets/bin/Data/sharedassets4.assets.split1" \
    -d "${WORK_DIR}/v54"

  # [6/7] repack_apk.py 参数增加
  "assets/bin/Data/sharedassets4.assets.split0=${WORK_DIR}/v54/assets/bin/Data/sharedassets4.assets.split0" \
  "assets/bin/Data/sharedassets4.assets.split1=${WORK_DIR}/v54/assets/bin/Data/sharedassets4.assets.split1"
  ```
  并在 `[7/7]` Gate 3 中针对 `${SIGNED_APK}`（而非仅 `${UNSIGNED_APK}`）核验 `HDScenes.unity3d` 与 `sharedassets4.assets.split0/split1` 的 SHA-256。

---

## 二、P1 功能失效 / 同步错乱 / 隐私泄露 / 网络阻塞

### P1-01：多处 UI Toast 将服务器公网 IP 与端口直接暴露在手机画面上（隐私泄露）
- **定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:189`：
    `ShowToast("服务器端口格式错误 (示例: 42.194.211.103:19100)");`
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:212`：
    `ShowToast("请输入6位数字房间号 (当前服 " + WemobaLanSession.ServerHost + ":" + WemobaLanSession.ServerPort + ")");`
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:225, 232`：
    `"已切至 " + newHost + ":" + newPort + "，输6位房号"` / `"已切换服务器至 " + newHost + ":" + newPort`
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:486`：
    `WemobaLanNativeRoomUI.ShowToast("连接联机服务器失败 (" + ServerHost + ":" + ServerPort + ")", 2.5f);`
- **补充检查**：`moba.920xingke.com` 在当前 `client-patch/` 中出现次数为 `0`（仍硬编码 `42.194.211.103`，共 7 处）。`StatusMessage`（`WemobaLanSession.cs:240, 444, 448`）也拼接了 `ServerHost:ServerPort`，目前 `OnGUI` 未渲染但若后续展示同样会泄露。
- **根因分析**：面向玩家的错误提示与输入提示直接拼接了 `ServerHost`/`ServerPort` 与默认公网 IP 示例。
- **最小修复代码片段**：
  ```csharp
  // 第 189 行
  ShowToast("端口格式不正确，请输入 1~65535 的数字");
  // 第 212 行
  ShowToast("请输入6位数字房间号");
  // 第 225 / 232 行（不回显具体 IP/域名）
  ctrl.idTxt.label.text = "服务器已更新，请输入6位房号";
  ShowToast("已切换联机服务器", 2.2f);
  // WemobaLanSession.cs:486
  WemobaLanNativeRoomUI.ShowToast("连接联机服务器失败，请检查网络后重试", 2.5f);
  ```

### P1-02：`REPLAY_RESP` 空返回时可能触发无限重放请求风暴，且 `_frameBuffer` 无上限
- **定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:591-609`
  - `wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:270-285`
- **触发场景**：网络抖动/断线重连后收到服务端 `MSG_REPLAY_RESP (0x33)`，当 `hasMore == true` 但本批未推进 `maxGot`（例如 `list.Count == 0` 或帧号全部 `<= LastExecutedFrame`）。
- **根因分析**：代码在 `if (hasMore && maxGot < latest)` 分支直接将 `_lastReplayReqTime = 0f` 并立刻发送下一条 `REPLAY_REQ(maxGot + 1, 0)`，绕过 0.8s 节流保护，可能形成高频请求死循环；此外 `_frameBuffer` 对乱序/超前帧没有任何容量上限。
- **最小修复代码片段**：
  ```csharp
  uint prevExecuted = LastExecutedFrame;
  // ...填入 _frameBuffer 并更新 maxGot...
  if (hasMore && list.Count > 0 && maxGot > prevExecuted && maxGot < latest)
  {
      _lastReplayReqTime = 0f;
      SendReplayReq(maxGot + 1, 0);
  }
  ```

### P1-03：队员在 3D 选人界面点「返回」会被下一条 `ROOM_STATE` 强制拉回，形成弹窗死循环
- **定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:301-306`
  - `wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:620-635`
- **触发场景**：房主处于 3D 选人（`hostView.SummonerSkill2 == 1`）期间，队员在 `PVPHeroSelectCtrl` 点击返回按钮回到房间。
- **根因分析**：`OnHeroSelectHidden` 将 `PickingHeroViaNativeUI` 置 `false`；但在房主或任意玩家 0.25s 后再次触发 `ROOM_STATE` 广播时，`OnRoomStateUpdated` 只判断 `hostInHeroSelect && !PickingHeroViaNativeUI`，于是再次强制调用 `EnterNative3DHeroSelect()` 把队员拉回选人页。
- **最小修复代码片段**：
  增加边缘触发记录（仅在 `hostInHeroSelect` 从 `false -> true` 跳变时自动拉起队员 3D 选人，或记录 `_lastAutoEnteredHeroSelectRoomCode` / 标记 `_guestBackedOutOfHeroSelect`）：
  ```csharp
  private static bool _guestDismissedHeroSelect = false;
  // OnHeroSelectHidden 非房主返回时置 _guestDismissedHeroSelect = true;
  // OnRoomStateUpdated 当 !hostInHeroSelect 时重置为 false；
  // 仅当 hostInHeroSelect && !_guestDismissedHeroSelect && !PickingHeroViaNativeUI 时自动拉起。
  ```

### P1-04：TCP `ConnectWorker` 无超时控制、无 IPv6 回退、且并发 `ConnectAsync` 存在竞态覆盖
- **定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanSocket.cs:51-73`（`ConnectAsync`）
  - `wemoba-lan/client-patch/runtime/WemobaLanSocket.cs:75-142`（`ConnectWorker`）
- **触发场景**：
  1. 弱网/丢包环境下连接超时阻塞 60–120 秒，`_connecting` 长期卡死。
  2. 纯 IPv6 / NAT64 蜂窝网络下，DNS 同时返回 IPv4 与 IPv6 地址，仅尝试首个 IPv4 失败即直接抛错。
  3. 玩家快速重连或切换服务器连续调用 `ConnectAsync()` 时，未递增连接代次 `connectGen`，旧 `ConnectWorker` 线程仍可能在通过 `_running` 检查后覆盖 `_socket` 并启动第二套收发线程。
- **根因分析**：使用反射调用阻塞式 `Socket.Connect(EndPoint, bool)`；无候选地址回退循环；缺少单调递增的 `_connectGeneration` 令牌。
- **最小修复代码片段**：
  引入 `private int _connectGen = 0;` 并在 `ConnectAsync` 中 `int myGen = Interlocked.Increment(ref _connectGen);` 传入线程，线程内每次更新状态前校验 `if (!_running || myGen != _connectGen)`；DNS 解析后遍历候选地址列表逐个尝试连接（先 IPv4 后 IPv6），并设定 `sock.SendTimeout = 5000;` / `sock.ReceiveTimeout`（或独立超时看门狗定时 `sock.Close()`）。

### P1-05：战斗结束 `OnBattleComplete` 立即清空 `IsOnlineGame` 与 `CurrentMatchInit`，可能影响结算画面收尾
- **定位**：
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:376-403`（`ReportEndMatch`）
  - `wemoba-lan/client-patch/runtime/WemobaLanSession.cs:405-425`（`ResetOnlineState`）
- **触发场景**：基地被毁进入 `PvcMobaPhase_Complete::OnEnter` 时。
- **根因分析**：`ReportEndMatch` 在发出 `END_MATCH_REQ` 与 `LEAVE_ROOM_REQ` 后立刻同步调用 `ResetOnlineState()`，清空 `IsOnlineGame`、`CurrentMatchInit` 与 `_actorIdToSlot`，而战斗场景与结算 UI 尚未卸载，此时 `OnGodxHeadName`、`IsLocalHeroOverride` 或 `WemobaLanLockstepDriver.OnFixedUpdate` 若再次执行会误走离线分支或读到空对象。
- **最小修复代码片段**：在 `ReportEndMatch` 中仅置 `MatchEndReported = true` 并断开/离房；保留 `CurrentMatchInit` 与只读昵称映射直到切回大厅或下一次 `HandleMatchInit` / `ResetOnlineState` 时统一清理，同时在 `ResetOnlineState` 中清零 `_nextAutoReconnectTime = 0f`、`_lastReplayReqTime = 0f` 并调用 `WemobaLanNativeRoomUI.OnLeftRoom()`。

### P1-06：`WemobaLanLockstepDriver::Start` 回退分支未同步更新 `MySlot`
- **定位**：`wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:109-115`
- **触发场景**：异常情况下 `myControlledActor` 未匹配到指定槽位，触发兜底绑定 `BlueTeam.Members[0]`。
- **根因分析**：局部 `myPlayerId` 改成了 `1`，但未同步更新 `WemobaLanSession.MySlot = 0`，后续 `CaptureAndSendLocalInputs()` 仍按旧 `MySlot + 1` 发送指令。
- **最小修复代码片段**：在兜底分支补上 `WemobaLanSession.MySlot = 0; WemobaLanSession.MyTeam = 1;`。

### P1-07：`WemobaLanDetRandom.SeedAll` 对延迟初始化的 `BattleRandMgr.Inst` 未做兜底
- **定位**：`wemoba-lan/client-patch/runtime/WemobaLanDetRandom.cs:37-40`
- **触发场景**：`Battle::OnInit()` 执行时 `BattleRandMgr.Inst` 尚未创建。
- **根因分析**：`if (BattleRandMgr.Inst != null)` 跳过设种子，后续战斗中 `BattleRandMgr.Inst` 首次访问时会使用无种子 `System.Random`。
- **最小修复代码片段**：若允许，改为直接访问/触发初始化后再设种子，或在 `WemobaPatcher.cs` 中把 `BattleRandMgr::.ctor`（已包含在 `randomCtorTypes` 中）确保替换为 `CreateDetRandom()`，并记录日志校验替换计数 `> 0`。

---

## 三、P2 边界瑕疵与工程健壮性

### P2-01：`WemobaLanRoomOverlay.OnGUI` 已彻底清除 `GUI.matrix` 与 `GUILayout`，仅需关注挖孔屏安全区
- **定位**：`wemoba-lan/client-patch/runtime/WemobaLanRoomOverlay.cs:106-163`
- **核验结论**：✅ **合规**。第 125 行强制 `GUI.matrix = Matrix4x4.identity;`，第 161 行 `finally` 还原，全程零 `GUILayout` 调用，全部使用基于 `Screen.width`/`Screen.height` 的物理像素 `Rect`（在 `3192×1368` 全面屏下触摸坐标 1:1 精确）。
- **微瑕**：`barX = Mathf.Round(sw * 0.165f)` 在极窄/特殊挖孔位置上仍建议保留一点可配置余量；且 `OnDestroy` 才调用 `Disconnect()`，缺少 `OnApplicationPause(bool)` 处理切后台时清空或暂停 `_inbox` 堆积。

### P2-02：`WemobaLanSocket` 队列上限与静默丢包
- **定位**：`wemoba-lan/client-patch/runtime/WemobaLanSocket.cs:174-177, 297-300`
- **风险**：`_outbox.Count > 4096` 时静默 `return` 丢弃输入帧；`_inbox` 无上限，切后台主线程挂起期间可能无限堆积帧广播包。
- **建议**：`_outbox` 超限触发 `OnSocketFault` 进入重连；`OnApplicationPause(true)` 标记后台状态。

### P2-03：`WemobaLanNativeRoomUI` 中 `OnLeftRoom()` 未在切换房间时调用，存在 `GameObject` 字典残留
- **定位**：`wemoba-lan/client-patch/runtime/WemobaLanSession.cs:256, 307` 与 `WemobaLanNativeRoomUI.cs:322-325`
- **风险**：已在房间内直接调用 `RequestCreateRoom`/`RequestJoinRoom` 时仅调用了 `ResetOnlineState()`，未调用 `WemobaLanNativeRoomUI.OnLeftRoom()` 清理 `_emptySlotUiPosMap`（持有已销毁 `GameObject` 强引用）。
- **建议**：在 `ResetOnlineState()` 末尾统一调用 `WemobaLanNativeRoomUI.OnLeftRoom()`。

### P2-04：`WemobaLanNativeRoomUI.Tick` 在已锁定时切换英雄模型会保持 `ready=true`
- **定位**：`wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:769-789`
- **风险**：玩家锁定后仍在 3D 舞台左右浏览英雄，0.25s 广播会带着 `keepReady = true` 直接把已锁定英雄替换成新浏览的英雄。
- **建议**：`if (keepReady) return;`（已锁定状态下不再自动同步浏览切换，除非玩家明确解锁/重选）。

### P2-05：`repack_apk.py` / `sign_apk.py` / `build.sh` 打包脚本边界项
- **定位**：
  - `wemoba-lan/client-patch/patcher/repack_apk.py:42-48`：仅对 `ZIP_STORED` 做 4 字节对齐，未做 16KB 对齐。**实测核验**：当前 `wemoba-lan-v1-signed.apk` 内所有 `.so` 与 `resources.arsc` 均为 `comp=8 (ZIP_DEFLATED)`，因此不会触发 Android 15/16 的 16KB 未压缩 `.so` 直映射校验失败，可正常安装。
  - `wemoba-lan/client-patch/patcher/sign_apk.py:239-250`：`APK Signing Block` 自身大小补齐到了 4096 字节倍数，但 `sig_block_offset` 本身未强制 4096 对齐（不影响 v2 签名有效性，但严格来说页对齐通常要求偏移也对齐）。
  - `wemoba-lan/client-patch/build.sh:172-176`：缺少 `openssl` 时静默跳过签名仍输出 `BUILD SUCCEEDED!`。
  - `wemoba-lan/client-patch/build.sh:180-198`：Gate 3 校验的是 `${UNSIGNED_APK}` 而非最终产出的 `${SIGNED_APK}`。

### P2-06：`WemobaLanLockstepDriver.ExecuteSingleAuthoritativeFrame` 缺少 `mLastInputCollection` 空检查
- **定位**：`wemoba-lan/client-patch/runtime/WemobaLanLockstepDriver.cs:314`
- **建议**：在 `Clear()` 前补 `if (mLastInputCollection == null) mLastInputCollection = new BattleInputCollection();`。

### P2-07：`WemobaLanNativeRoomUI.RefreshTeamPanel` 读取禁用态子标签可能返回 `null`
- **定位**：`wemoba-lan/client-patch/runtime/WemobaLanNativeRoomUI.cs:402`
- **建议**：改用 `panel.acvBtn.GetComponentInChildren<UILabel>()` 的安全判断或传入 `includeInactive: true`（Unity 4.6 仅部分重载支持，或遍历子 `Transform`）。

---

## 四、已核验通过的关键红线（未发现 Bug）

1. **`WemobaPatcher.cs` `PromoteVisibility` 字段序列化安全**：`MakeTypeAndMembersPublic`（178-181 行）对每个非公有、非静态、无 `[SerializeField]` 的字段均 100% 标记 `IsNotSerialized = true`，符合 Unity 4.6/4.7 反序列化红线。
2. **`WemobaPatcher.cs` 短跳转展开与 Unity 2.0 `mscorlib` 隔离**：`ExpandShortBranches`（294-318 行）覆盖全部 14 种短跳指令；`RunApply`（236-243 行）与 `build.sh` Gate 1/2 严格校验零 `mscorlib 4.0` 引用、零跨模块泛型 `MethodSpec`、零 `BROKEN` token。
3. **`LanProtocol.cs` 40B `comm_sync_struct` 字节序与偏移**：外层包头 4B BE 长度 + 1B `MsgType`，内部 40B `comm_sync_struct` 严格按 Little-Endian 偏移 `0..36` 读写 `cmd_id, player_id, frame_cnt, t1..t7`，与 `docs/protocol-spec.md` 一致。
4. **`WemobaLanSocket.cs` TCP 半包/粘包拆包**：`ReadExact` 循环读满 4B 包头与 `bodyLen` 包体并校验上限 `1MB`，无半包/粘包错位。
5. **`WemobaLanRoomOverlay.cs` 全面屏触控坐标**：零 `GUI.matrix` 缩放、零 `GUILayout`，纯物理像素坐标。
6. **`patch_maindata.py` 偏移安全**：严格校验 `mainData` 长度 (`7,458,780`) 及全部原始字节值后原位写入，文件尺寸零变化。
7. **`HDScenes.unity3d` 双处替换与缓存刷新**：`WemobaPatcher.cs:562-589` 同步替换 `.mresource 'qmcs.hd.HDScenes.unity3d'` 并修改 4 处 `HDScenes_92f25a2d.unity3d` → `HDScenes_afc8dab5.unity3d`；`build.sh` 同步替换 `assets/Res/HDScenes.unity3d`。
