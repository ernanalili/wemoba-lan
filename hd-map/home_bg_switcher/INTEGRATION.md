# `WemobaHomeBgSwitcher` 1 分钟无痛合入指南（`INTEGRATION.md`）

本文档说明如何将独立交付的 `WemobaHomeBgSwitcher.cs` 合入 `wemoba-lan/client-patch/`（编译进 `WemobaLanRuntime.dll` 并在 `WemobaPatcher.cs` 注入非泛型钩子）。

## 1. 关键逆向结论提醒（`MainMenuCtrl` vs `MainEntryCtrl`）

实证反编译 `Assembly-CSharp.dll` 发现，首页 UI 由两个独立脚本分工协作：
- **`MainMenuCtrl`**（`MonoBehaviour`，挂于 `MoneyBarCtrl.RoleHeadCtrl`）：仅管理左上角玩家头像框、等级与经验条（`RoleHead`、`RoleCorpsObj`、`RoleExpSlider`），本身**不持有背景对象**。
- **`MainEntryCtrl`**（继承 `BaseUI`，挂于 `"MainUI"` 首页主界面）+ **`MainEntryLogic`**（`UIEntryFun.START_ENTRY`）：**真正的首页英雄动态背景宿主**！
  - 启动时 `MainEntryCtrl::LoadMainUIGifConfig()` 从 `BackgroundGifDesc`（原表仅配了 7 张，漏掉了包内自带的 `UI_BG_djzs`、`UI_BG_jlns`、`UI_BG_lfe` 3 张隐藏原版动态背景）按 `PlayerPrefs["HeroAdvertise"]` 轮换选出 `MainEntryCtrl.activityPrefabPath`；
  - `MainEntryLogic::PreLoad()` 调用 `ResProxy.Res.Load` 加载 `assets/Res/UI_BG_*.bytes` 存入 `MainEntryCtrl.activityPrefab`；
  - `MainEntryCtrl::OnShow(object)` 通过 `NGUITools.AddChild(gameObject, MainEntryCtrl.activityPrefab)` 实例化挂载为 `this.activityObj`，并调用 `this.ForceDrawCall()` 刷新 `fHomePagePanel`。

`WemobaHomeBgSwitcher.cs` 同时提供了 `MainEntryCtrl` 与 `MainMenuCtrl` 两套非泛型静态入口，推荐按下方三步一次性合入。

## 2. 第一步：复制源码至 `client-patch/runtime/`

将 `WemobaHomeBgSwitcher.cs` 复制到 `wemoba-lan/client-patch/runtime/WemobaHomeBgSwitcher.cs`（`build.sh` 第 3 步会自动编译 `runtime/*.cs` 进入 `WemobaLanRuntime.dll`）。

## 3. 第二步：在 `runtime/LanHooks.cs` 增加 5 个非泛型静态跳板方法

在 `WemobaLan.LanHooks` 类末尾追加以下 **public static 非泛型**方法（零跨模块 `MethodSpec`）：

```csharp
        // ---------------- Feature D: Original 10 Hero Home Background Switcher ----------------

        public static string ResolveSavedHomeBgKey(string fallbackKey)
        {
            return WemobaHomeBgSwitcher.ResolveSavedBgKey(fallbackKey);
        }

        public static void OnMainEntryShow(MainEntryCtrl entry)
        {
            WemobaHomeBgSwitcher.OnMainEntryShow(entry);
        }

        public static void OnMainEntryHide(MainEntryCtrl entry)
        {
            WemobaHomeBgSwitcher.OnMainEntryHide(entry);
        }

        public static void OnMainMenuShow(MainMenuCtrl ctrl)
        {
            WemobaHomeBgSwitcher.OnMainMenuShow(ctrl);
        }

        public static void OnMainMenuHide(MainMenuCtrl ctrl)
        {
            WemobaHomeBgSwitcher.OnMainMenuHide(ctrl);
        }
```

（可选：在 `LanHooks.EnsureBootstrap()` 内顺手加一行 `WemobaHomeBgSwitcher.EnsureCreated();` 作为双保险。）

## 4. 第三步：在 `patcher/WemobaPatcher.cs` 补充 `PromoteVisibility` 与 IL Hook 点

### 4.1 `PromoteVisibility(ModuleDefinition mod)` 补充类型

在 `WemobaPatcher.cs` 的 `PromoteVisibility` 方法 `fullTypePromotions` 数组中追加两项：

```csharp
                "MainMenuCtrl",
                "MainEntryCtrl"
```

> **序列化安全铁律（`fd.IsNotSerialized = true`）**：
> `MainEntryCtrl`（拥有私有实例字段 `private GameObject activityObj`、`private int count`）与 `MainMenuCtrl` 均为挂载在首页 Prefab 上的 `MonoBehaviour`。将其私有实例字段提升为 `public` 时，**必须保持现有 `MakeTypeAndMembersPublic` 中的保护逻辑**：
> ```csharp
> if (!fd.IsStatic && !hasSerializeField)
> {
>     fd.IsNotSerialized = true;
> }
> fd.IsPublic = true;
> ```
> 若漏设 `fd.IsNotSerialized = true`，Unity 4.7 反序列化 V54 原版 `sharedassets4.assets` / `MainUI` 预制体时会把原本未序列化的私有字段误当作序列化字段读取，导致组件字段错位或空引用！现有 `WemobaPatcher.MakeTypeAndMembersPublic` 已内置该逻辑，直接放入 `fullTypePromotions` 即可安全公开 `MainEntryCtrl.activityPrefabPath`（静态）、`MainEntryCtrl.activityObj`（实例 + `NotSerialized`）与 `MainEntryCtrl.ForceDrawCall()`。

### 4.2 在 `RunApply` 中注入 5 处精确非泛型 IL Hook

在 `WemobaPatcher.cs` 新增 `ApplyFeatureDHomeBgSwitcher(mod, hooksType)` 并在 `RunApply` 中调用：

| 序号 | 目标类型与确切方法签名 | 注入位置 | 注入的非泛型 `LanHooks` 调用与精确 IL 逻辑 | 作用 |
| :--- | :--- | :--- | :--- | :--- |
| 1 | `System.String MainEntryCtrl::LoadMainUIGifConfig()`（0 参数，静态） | 方法入口（`Instructions[0]` 之前） | 注入：`ldnull` -> `call string LanHooks::ResolveSavedHomeBgKey(string)` -> `stloc vSaved; ldloc vSaved; brfalse origFirst; ldloc vSaved; ret`（栈严格平衡） | 冷启动首次 `PreLoad` 直接加载玩家上次选中的英雄背景（不浪费内存先加载随机背景） |
| 2 | `System.Void MainEntryCtrl::OnShow(System.Object param)`（1 参数，实例） | 所有 `ret` 指令之前（`InsertBeforeEveryRet`） | `ldarg.0` -> `call void LanHooks::OnMainEntryShow(MainEntryCtrl)` | 每次进入/返回首页 `"MainUI"` 时激活切换按钮并校验/挂载已保存的 `activityObj` |
| 3 | `System.Void MainEntryCtrl::OnHide(System.Boolean isDestroy)`（1 参数，实例） | 方法入口（`PrependVoidCall`） | `ldarg.0` -> `call void LanHooks::OnMainEntryHide(MainEntryCtrl)` | 切入任何子页面隐藏 `"MainUI"` 时立即收起背景下拉面板并隐藏入口 |
| 4 | `System.Void MainMenuCtrl::Start()`（0 参数，实例） | 所有 `ret` 指令之前（`InsertBeforeEveryRet`） | `ldarg.0` -> `call void LanHooks::OnMainMenuShow(MainMenuCtrl)` | 绑定左上角 `MainMenuCtrl` 实例引用并触发兜底同步 |
| 5 | `System.Void MainMenuCtrl::OnDestroy()`（0 参数，实例） | 方法入口（`PrependVoidCall`） | `ldarg.0` -> `call void LanHooks::OnMainMenuHide(MainMenuCtrl)` | 场景销毁时安全解绑 `MainMenuCtrl` 引用 |

可直接粘贴到 `WemobaPatcher.cs` 的现成实现代码：

```csharp
        private static void ApplyFeatureDHomeBgSwitcher(ModuleDefinition mod, TypeDefinition hooksType)
        {
            MethodReference resolveBgKey = ImportHook(mod, hooksType, "ResolveSavedHomeBgKey", 1);
            MethodReference onEntryShow = ImportHook(mod, hooksType, "OnMainEntryShow", 1);
            MethodReference onEntryHide = ImportHook(mod, hooksType, "OnMainEntryHide", 1);
            MethodReference onMenuShow = ImportHook(mod, hooksType, "OnMainMenuShow", 1);
            MethodReference onMenuHide = ImportHook(mod, hooksType, "OnMainMenuHide", 1);

            TypeDefinition mainEntry = RequireType(mod, "MainEntryCtrl");
            TypeDefinition mainMenu = RequireType(mod, "MainMenuCtrl");

            // 1. MainEntryCtrl::LoadMainUIGifConfig() -> 优先返回 PlayerPrefs 保存的 wemoba_home_bg_id
            MethodDefinition loadGifCfg = RequireMethod(mainEntry, "LoadMainUIGifConfig", 0);
            {
                ExpandShortBranches(loadGifCfg.Body);
                loadGifCfg.Body.InitLocals = true;
                VariableDefinition vSaved = new VariableDefinition(mod.TypeSystem.String);
                loadGifCfg.Body.Variables.Add(vSaved);
                ILProcessor il = loadGifCfg.Body.GetILProcessor();
                Instruction origFirst = loadGifCfg.Body.Instructions[0];

                il.InsertBefore(origFirst, il.Create(OpCodes.Ldnull));
                il.InsertBefore(origFirst, il.Create(OpCodes.Call, resolveBgKey));
                il.InsertBefore(origFirst, il.Create(OpCodes.Stloc, vSaved));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vSaved));
                il.InsertBefore(origFirst, il.Create(OpCodes.Brfalse, origFirst));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ldloc, vSaved));
                il.InsertBefore(origFirst, il.Create(OpCodes.Ret));
            }

            // 2. MainEntryCtrl::OnShow(object) & OnHide(bool)
            InsertBeforeEveryRet(
                RequireMethod(mainEntry, "OnShow", 1),
                onEntryShow,
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            PrependVoidCall(
                RequireMethod(mainEntry, "OnHide", 1),
                onEntryHide,
                Instruction.Create(OpCodes.Ldarg_0)
            );

            // 3. MainMenuCtrl::Start() & OnDestroy()
            InsertBeforeEveryRet(
                RequireMethod(mainMenu, "Start", 0),
                onMenuShow,
                il => new Instruction[] { il.Create(OpCodes.Ldarg_0) }
            );
            PrependVoidCall(
                RequireMethod(mainMenu, "OnDestroy", 0),
                onMenuHide,
                Instruction.Create(OpCodes.Ldarg_0)
            );

            Console.WriteLine("[WemobaPatcher] Applied Feature D: Original 10 Hero Home Background Switcher hooks");
        }
```

## 5. 交互与兼容性验收清单

- **纯物理像素零偏移**：`WemobaHomeBgSwitcher.OnGUI()` 全程固定 `GUI.matrix = Matrix4x4.identity`，零 `GUILayout.BeginArea`，所有按钮 `Rect` 与 `fontSize` 均由物理像素 `Screen.width` / `Screen.height` 直接算出，在魅族 `3192×1368` 等超宽刘海屏上点击热区 100% 精准对齐。
- **不遮挡任何原版按钮与联机入口**：折叠态在顶栏 `联机开黑` 按钮左侧空白安全区呈现紧凑双按钮 `[背景:极光女神 [+]]` + `[换>]`（既可点 `换>` 一键顺切下一张，也可点主按钮展开 2×5 十英雄网格直选），自动在进入对战、打开任何子界面或弹出联机大厅/备战/聊天窗口时隐藏。
- **持久记忆**：每次切换自动写入 `PlayerPrefs["wemoba_home_bg_id"]` 并 `PlayerPrefs.Save()`，下次冷启动通过 `LoadMainUIGifConfig` 首部钩子直读恢复。
