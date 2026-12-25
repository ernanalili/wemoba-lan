# 包 1 极速构建与双向数据覆写工具链速查（`feat/toolchain-cas-data-pipeline`）

> 所在 Worktree：`/Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan-toolchain`  
> 跨 Worktree 共享只读缓存：`/Users/xianjuchuxiawushuiqi/全民超神/.wemoba-build-cas`（原子 `mv` 发布，多会话并发安全）

## 1. 极速构建与打包命令

```bash
cd /Users/xianjuchuxiawushuiqi/全民超神/wemoba-lan-toolchain

# 日常改 runtime/*.cs：全套 Gate 1b/1c/2 + 源码门禁，~0.4s 输出 out/staging/
bash client-patch/build.sh --dll-only

# 本地打完整 679 MB 双签名 APK（CAS + 单遍 fast_repack_sign + 全套 5 道门禁）
bash client-patch/build.sh

# 打 DEV_HOTFIX=1 热更底包（含 Runtime Resource Override 总闸门 ABI）
DEV_HOTFIX=1 HOTFIX_VERSION=v10.1-overlay bash client-patch/build.sh

# 强制禁用缓存 / 回退旧两步签名
bash client-patch/build.sh --no-cache
bash client-patch/build.sh --legacy-sign
```

## 2. 双向数据编译与热覆写工作流（188 张 TDR + 2,108 SkillFlow + 47 AI 行为树 + 388 刷怪表）

```bash
# 1) 验证 188/189 张 TDR 表 100% 逐字节 SHA-256 往返门禁（~1.3s）
python3 tools/data_compiler.py verify-roundtrip

# 2) 全量导出可无损编回的 TDR JSON（ref-assets-dump/tdr-editable/）
python3 tools/data_compiler.py dump-tdr --all

# 3) 全量提取 2,108 个明文技能逻辑流 XML（ref-assets-dump/skillflow/）
python3 tools/data_compiler.py dump-skillflow

# 4) 全量提取 47 棵明文 AI 行为树 XML（ref-assets-dump/bevtree/）
python3 tools/data_compiler.py dump-bevtree

# 5) 验证并全量解码 388 个 PVP/PVE 刷怪表为可双向编回的 JSON（ref-assets-dump/spawners/）
python3 tools/data_compiler.py dump-spawners --verify-only
python3 tools/data_compiler.py dump-spawners

# 6) 全量导出 35 张地图寻路/高度网格与 APK 散装配置（ref-assets-dump/maps/ & apk-configs/）
python3 tools/data_compiler.py dump-maps

# 7) 把修改后的 TDR / SkillFlow / BevTree / Spawner 一键编译打包成客户端叠层包（自动算聚合 data_hash）
#    目录结构：<src>/tdr/*.json + <src>/skillflow/**/*.xml + <src>/bevtree/*.xml + <src>/spawner/**/*.json
python3 tools/data_compiler.py build-overlay --source data-overlay-src --out data-overlay

# 8) 推入真机即时生效（无需重打 APK / AssetBundle；联机握手自动校验 data_hash 防窜场）
#    adb push data-overlay /sdcard/Android/data/com.tencent.tmgp.gods/files/wemoba_overlay
```

## 3. 全量 797 个 UI Prefab TypeTree 反射导出（只读查询）

```bash
# 基于 Mono.Cecil 重建 Unity 4.6.7p3 剥离的 TypeTree（99.61% MonoBehaviour 精确解析）
python3 tools/dump_ui_typetree.py
# 产物：ref-assets-dump/ui-all/_ui_typetree_manifest.json 及全部 797 个 UI 节点树 JSON
```
