# V54 红方 180° 镜头联动与选人界面皮肤「使用」按钮本地刷新规范

> 数据来源：`game-adventure-v54-android15.apk` 内 `Assembly-CSharp.dll` 的 `monodis` 反编译 IL（共 `1,756,997` 行，只读审计，未修改任何源码或 APK）。

---

## 一、红方 (`TeamType_Red = 0`) 官方 180° 镜头、摇杆、技能与小地图联动

### 1.1 关键枚举核验：`Moba.BattleTeamType` (`L1349383–L1349392`)

```csharp
public enum BattleTeamType
{
    InValid        = -1, // 0xffffffff
    TeamType_Red   = 0,  // 0x00000000
    TeamType_Blue  = 1,  // 0x00000001
    TeamType_White = 2,  // 0x00000002
}
```

> **重要提醒**：`PVPMobaBattle::InitBattleCamera` (`L1412043–L1412120`) 的 Prefab 命名与枚举值存在反向映射：
> - `gameContext.battleTeamType == 0` (`TeamType_Red`) → 加载 `Battle_Camera_Blue*`（`Battle_Camera_Blue_dld` / `Battle_Camera_Blue_5v5_Bigmap` / `Battle_Camera_Blue_5v5` / `Battle_Camera_Blue`）
> - `gameContext.battleTeamType == 1` (`TeamType_Blue`) → 加载 `Battle_Camera_Red*`（`Battle_Camera_Red_dld` / `Battle_Camera_Red_5v5_Bigmap` / `Battle_Camera_Red_5v5` / `Battle_Camera_Red`）
> - 若 `Is5v5Mode() && CoreEntry.m_isInHDScene`，自动在名称末尾追加 `"_HD"`，最终从 `"moba/Prefabs/camera/" + name` 加载。

### 1.2 核心字段与方法

| 类 / 成员 | IL 行号 | 作用 |
|---|---|---|
| `BattleCamera::RotateOfY` (`float`) | `L1294118` | 当前镜头绕 Y 轴的旋转角度（单位：度） |
| `BattleCamera::SetCameraRootLocalRotation(Quaternion)` | `L1295639–L1295665` | 设置 `m_cameraRoot.localRotation` 并**同步写入** `BattleCamera.get_Instance().RotateOfY = pos.eulerAngles.y`（全程序唯一写入点：`L1295663`） |
| `BattleCamera::ChangeScreenDirToWorld(Vector2 dir)` | `L1295550–L1295616` | 读取 `RotateOfY`；若 `RotateOfY > 0f`，将屏幕方向 `(x, y)` 旋转 `atan2(y, x) - PI_DIV_180 * RotateOfY` 并返回 `new Vector3(cos * len, 0f, sin * len)` |
| `MobaMiniMap::SetMapTexture` | `L1639965–L1640015` | 当 `battleTeamType == 0` (`TeamType_Red`) 时，调用 `mapAdjustSetting.GetAdjustRectSetting(id)` 设置 `mapUITexture.uvRect`，并调用 `GetAdjustRotSetting(id)` 设置 `mapUITexture.cachedTransform.localEulerAngles = new Vector3(0, 0, rot)` |
| `MobaMiniMap::PickMap` | `L1641935–L1641980` | 读取小地图 `localEulerAngles`，用 `Quaternion.Euler(-e.x, -e.y, -e.z)` 反向旋回世界角点，完成屏幕点击坐标到世界坐标的映射 |
| `MobaMiniMap::ClickMap` | `L1642180–L1642230` | 将点击位置转为 `MAMI_Logic.LogicVector3(x, z)` 后调用 `BattleSVRBattleSignalReq` / `AddSignalPoint`（`L1642191` 处的 `-180f` 仅为 `ShowTransParentTips` 提示文字的 Y 轴旋转） |

### 1.3 摇杆、技能指示器与滑屏是否自动跟随旋转？

**结论：是，自动跟随。** `BattleCamera::ChangeScreenDirToWorld` 的全部调用点（`ac.il` 全量检索）：

- `EasyJoyStickHandle` (`L11857`) — 移动摇杆
- `AidskillRecognizeHandle` (`L10599`, `L10857`) — 技能施法方向/辅助识别
- `LongPressHandle` (`L18550`) — 长按方向
- `ScreenSwipeHandle` (`L19654`) — 滑屏拖动
- `GamePlay` (`L1599533`) / `GamePlayOB` (`L1673338`) — 主玩法与观战输入

只要通过官方 `BattleCamera::SetCameraRootLocalRotation(Quaternion)` 设置镜头朝向（或直接由官方对应 Prefab 驱动），`RotateOfY` 会被自动更新，上述所有输入通道无需额外开关即可与旋转后的画面保持同向，不会出现反向操作或双端逻辑坐标不同步（`ChangeScreenDirToWorld` 输出的是统一的逻辑世界 XZ 方向）。

> 切勿只修改 `Transform.localRotation` 而不调用 `SetCameraRootLocalRotation`，否则 `RotateOfY` 仍为 `0f`，必然导致摇杆与技能方向反向。

### 1.4 可直接复制的非泛型静态方法（供 `WemobaPatcher.cs` / 本地补丁层调用）

```csharp
// 放置于非泛型静态工具类中（兼容 Mono 2.0 / .NET 3.5）
public static void ApplyBattleCameraRotationForTeam(int teamType, float redYawDegrees)
{
    BattleCamera cam = BattleCamera.get_Instance();
    if (cam == null) return;

    // TeamType_Red == 0, TeamType_Blue == 1
    float targetYaw = (teamType == 0) ? redYawDegrees : 0f;
    UnityEngine.Quaternion q = UnityEngine.Quaternion.Euler(0f, targetYaw, 0f);

    // 必须走官方 SetCameraRootLocalRotation，确保同步写入 BattleCamera.RotateOfY
    cam.SetCameraRootLocalRotation(q);
}
```

### 1.5 `WemobaPatcher.cs`（Mono.Cecil）IL 注入点建议

- **目标方法**：`PVPMobaBattle::InitBattleCamera`（在加载完相机 Prefab 且 `BattleCamera.get_Instance()` 已就绪的 `ret` 前）。
- **注入逻辑**：
  1. 确认官方 `battleTeamType == 0` 分支加载的 Prefab 是否已内置 180° 旋转（若未内置或使用自定义高清相机，则按需调用）：
  2. `ldc.i4.0`（或从 `CoreEntry.get_gameContext().battleTeamType` 读取）
  3. `ldc.r4 180.0`
  4. `call void WemobaCameraHelper::ApplyBattleCameraRotationForTeam(int32, float32)`
- **小地图核验**：`MobaMiniMap::SetMapTexture` 在 `battleTeamType == 0` 时已读取 `mapAdjustSetting.GetAdjustRotSetting(id)`；只要保留官方 `mapAdjustSetting` 且不绕过 `SetMapTexture`，`PickMap` 会自动以 `-localEulerAngles` 逆旋回世界坐标，无需额外改写点击公式。

---

## 二、纯 V54 3D 选人界面 (`PVPHeroSelectCtrl`) 皮肤卡片「使用」按钮本地立即生效与刷新

### 2.1 原生调用链与离线失效根因

`HeroSkinItem::UseSkin(GameObject go)` (`L743557–L743805`) 的分支逻辑：

1. 前置校验：`isTop`、`HeroSkinMgr::GetSkinExpireTime(skinId)`、英雄拥有状态（`LIMIT_HERO_FLAG` / `HeroCache::GetHeroSeverDataByID`）。
2. **`fromType == 2`（对局/3D 选人流程，`L743625–L743773`）**：
   - 若 `HeroSkinMgr::HasSkinById(heroId, skinId)` 为 `true`（`L743659–L743733`）：
     1. 调用 `heroModel.SetHeroModel(skinDesc)` 切换 3D 预览模型
     2. 校验 `IDIPInfo.GetSystemLimitHero(...)` 是否禁用该皮肤
     3. 写入 `BattleServerLogicCtrl.stTeamA.astPlayerList[0].SkinList[0] = skinId`
     4. 调用 `HeroSkinMgr::UseHeroSkin(heroId, skinId)`（`L745380–L745413`：写 `heroSeverData.dwUsingSkin = (uint)(ushort)skinId` 并调用 `LocalPreferences41::SaveSkin(heroId, skinId)`）
     5. 对当前 `HeroSkinItem` 及 `HeroSkinMgr.skinItemList` 中的所有卡片调用 `SetUseInCombat(skinId)`
   - 否则（`L743744–L743773`）：发送 `NetSyncMessage.get_Inst().BattleSVRChoseSkinReq(heroId, skinId)` 等待服务端回包。
3. **`else` 分支（`fromType != 2`，`L743777–L743804`）**：
   - 调用 `HeroSkinMgr::UseHeroSkin(heroId, skinId)`，再调用 `this.UpdateCtrls()`。

**离线失效根因**：
- 在无真实服务端时，`NetSyncMessage::BattleSVRChoseSkinReq` 不会收到回包，因此 `HeroCache::BackUseSkin(CSUseHeroSkinRes)` (`L713618–L713663`) 不会被触发，`"Event_CsUseSkin"` 事件也就不会广播。
- `HeroSkinItem::Awake` (`L741558`) 监听了 `"Event_CsUseSkin"`；`UpdateView` (`L742148`)、`UpdateCtrls` (`L742870`)、`ShowRemainTime` (`L743156`) 均通过 `HeroSkinMgr::GetUseSkinId(heroId)` 决定按钮显示「使用」还是「使用中」。
- 此外，如果离线环境下 `HasSkinById` 返回 `false`，直接走 `UseHeroSkin` 会被 `L745380` 处的 `HasSkinById` 检查拦截并弹出提示 `"1394"`。

### 2.2 可直接复制的非泛型静态 Trampoline（供 `WemobaPatcher.cs` 注入）

```csharp
using MOBAProtocol;
using Moba;

// 放置于非泛型静态工具类中（兼容 Mono 2.0 / .NET 3.5）
public static void ApplyLocalSkinSelection(HeroSkinItem item)
{
    if (item == null) return;

    int heroId = item.heroId;
    int skinId = item.skinId;

    // 1. 持久化到本地偏好
    LocalPreferences41.SaveSkin(heroId, skinId);

    // 2. 更新 HeroDataCS 当前使用皮肤，并同步更新选人界面的 3D 模型与本地数据
    MBHeroData heroData = HeroCache.GetHeroDataByID(heroId, false);
    if (heroData != null && heroData.get_heroSeverData() != null)
    {
        heroData.get_heroSeverData().dwUsingSkin = (uint)(ushort)skinId;
    }

    if (item.heroModel != null && item.skinDesc != null)
    {
        item.heroModel.SetHeroModel(item.skinDesc);
    }

    if (BattleServerLogicCtrl.stTeamA != null &&
        BattleServerLogicCtrl.stTeamA.astPlayerList != null &&
        BattleServerLogicCtrl.stTeamA.astPlayerList.Length > 0 &&
        BattleServerLogicCtrl.stTeamA.astPlayerList[0] != null &&
        BattleServerLogicCtrl.stTeamA.astPlayerList[0].SkinList != null &&
        BattleServerLogicCtrl.stTeamA.astPlayerList[0].SkinList.Length > 0)
    {
        BattleServerLogicCtrl.stTeamA.astPlayerList[0].SkinList[0] = skinId;
    }

    // 3. 构造本地回包并走官方 HeroCache::BackUseSkin，触发 Event_CsUseSkin 广播
    CSUseHeroSkinRes res = new CSUseHeroSkinRes();
    res.chResult = 0;
    res.dwHeroID = (uint)heroId;
    res.dwSkinID = (uint)skinId;
    HeroCache.BackUseSkin(res);

    // 4. 立即刷新当前卡片与列表内所有皮肤卡片的「使用 / 使用中」状态
    item.SetUseInCombat(skinId);
    if (HeroSkinMgr.skinItemList != null)
    {
        for (int i = 0; i < HeroSkinMgr.skinItemList.Count; i++)
        {
            HeroSkinItem other = HeroSkinMgr.skinItemList[i];
            if (other != null)
            {
                other.SetUseInCombat(skinId);
                other.UpdateCtrls();
            }
        }
    }
    item.UpdateCtrls();
}
```

### 2.3 `WemobaPatcher.cs`（Mono.Cecil）IL 注入点建议

- **注入点 A（推荐，统一兜底）**：在 `HeroSkinItem::UseSkin(GameObject)` 中，`IL_0243`（调用 `NetSyncMessage::BattleSVRChoseSkinReq` 之前/替代处），将原本的 `get_Inst() -> heroId -> skinId -> callvirt BattleSVRChoseSkinReq` 替换为：
  ```text
  ldarg.0
  call void WemobaSkinHelper::ApplyLocalSkinSelection(class HeroSkinItem)
  br IL_018c
  ```
- **注**：若离线环境对 `HeroSkinItem` 字段（`heroId`、`skinId`、`heroModel`、`skinDesc`）及 `UpdateCtrls` 方法存在 `private` 访问限制，使用 `Mono.Cecil` 注入时只需在 `WemobaPatcher.cs` 中将相关目标或调用通过 `BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public` 或在程序集内修改 `IsPublic = true` 即可。
- **字段核验**：在向 `CSUseHeroSkinRes` 赋值前，建议核对 `Assembly-CSharp-firstpass.dll` 中 `CSUseHeroSkinRes` 的精确字段名（`chResult`、`dwHeroID`、`dwSkinID` 等，已确认 `HeroCache::BackUseSkin` 使用 `chResult` 与 `dwSkinID`）。

---

## 三、变更范围与核验状态

- **只读操作**：未修改任何项目源码或 APK。
- **待接入方确认**：
  - `PVPHeroSelectCtrl` 与 `HeroSkinItem` 在部分私有字段上的可见性（按 `Mono.Cecil` 或反射调整）。
  - `CSUseHeroSkinRes` 的 `dwHeroID` 字段名（`HeroCache::BackUseSkin` 只读取 `chResult` 和 `dwSkinID`，`dwHeroID` 以 `Assembly-CSharp-firstpass.dll` 实际定义为最终准绳）。
