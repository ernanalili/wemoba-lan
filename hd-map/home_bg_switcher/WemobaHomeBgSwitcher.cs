using System;
using System.Reflection;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 《全民超神》首页 10 张原版官方动态英雄背景切换模块（独立合入 WemobaLanRuntime.dll）。
    ///
    /// 核心设计约束：
    /// 1. 严格兼容 Unity 4.7 Mono 2.0 (mscorlib 2.0.5.0 / System 2.0.5.0)，零跨模块泛型调用。
    /// 2. 严禁使用 GUI.matrix 缩放与 GUILayout.BeginArea：强制 GUI.matrix = Matrix4x4.identity，
    ///    全部采用基于 Screen.width / Screen.height 的纯物理像素绝对坐标计算 Rect 与字号，
    ///    彻底杜绝魅族 3192x1368 等超宽全面屏上的 IMGUI 触摸偏移。
    /// 3. 复用原版 ResProxy.Res.Load(string, OnFinshInterface) 非泛型异步管线（底层 ABItemMgr
    ///    自动执行 AssetBundle.Unload(false) 并移出缓存表），切换时安全销毁旧 activityObj、
    ///    更新 MainEntryCtrl.activityPrefab 并跨帧节流触发 Resources.UnloadUnusedAssets()，零内存泄漏。
    /// </summary>
    public sealed class WemobaHomeBgSwitcher : MonoBehaviour, ResProxy.OnFinshInterface
    {
        public const string PrefsKey = "wemoba_home_bg_id";

        private struct BgItem
        {
            public string Key;
            public string ZhShort;
            public string ZhFull;
            public string AsciiShort;
            public string AsciiFull;

            public BgItem(string key, string zhShort, string zhFull, string asciiShort, string asciiFull)
            {
                Key = key;
                ZhShort = zhShort;
                ZhFull = zhFull;
                AsciiShort = asciiShort;
                AsciiFull = asciiFull;
            }
        }

        // 经 Tdr.bytes (HeroSkinDesc / CreatureDescNew / BackgroundGifDesc) 与包内 Texture2D 贴图双重实证的 10 张原版动态英雄背景
        private static readonly BgItem[] Catalog = new BgItem[]
        {
            new BgItem("UI_BG_jgns", "极光女神", "1. 极光女神 · 菲欧娜", "#1 JGNS", "1. JGNS (AURORA)"),
            new BgItem("UI_BG_ydn",  "雅典娜",   "2. 智慧女神 · 雅典娜", "#2 YDN",  "2. YDN (ATHENA)"),
            new BgItem("UI_BG_szs",  "圣战神",   "3. 圣战神 · 凯文",     "#3 SZS",  "3. SZS (KEVIN)"),
            new BgItem("UI_BG_jlns", "精灵女神", "4. 精灵女神 · 狄安娜", "#4 JLNS", "4. JLNS (DIANA)"),
            new BgItem("UI_BG_aywz", "暗影舞者", "5. 暗影舞者 · 天舞",   "#5 AYWZ", "5. AYWZ (DANCER)"),
            new BgItem("UI_BG_lfe",  "拉斐尔",   "6. 风暴天使 · 拉斐尔", "#6 LFE",  "6. LFE (RAPHAEL)"),
            new BgItem("UI_BG_xsm",  "小师妹",   "7. 超神小师妹 · 菲莉", "#7 XSM",  "7. XSM (SISTER)"),
            new BgItem("UI_BG_zltj", "功夫之神", "8. 功夫之神 · 阿宝",   "#8 ZLTJ", "8. ZLTJ (PANDA)"),
            new BgItem("UI_BG_djzs", "地精之神", "9. 地精之神 · 皮奇",   "#9 DJZS", "9. DJZS (GOBLIN)"),
            new BgItem("UI_BG_srzs", "兽人之神", "10. 兽人之神 · 欧克",  "#10 SRZS","10. SRZS (ORC)")
        };

        // 裸首页（START_ENTRY）常驻或被动非模态轻提示白名单：
        // 除该白名单外的任何 UIManager._interface 激活面板（包括 UI_PVPTeamPanel / PVPTeamPanelCtrl、
        // PVPRoomTips / PVPRoomTipsCtrl、PVPRoomWait、MessageBox、ConsoleFrame、ChatPanel、newSignPanel、
        // ActivityPanel、NoticePanel、RoleCorpsPanel、SystemSetting 及全部二级界面）一旦激活即立即隐藏背景按钮。
        // 注：ConsoleMenu 在 CoreEntry.g_isDebugConfig 为 true 时由 MainEntryLogic::PreLoadFinish 常驻挂载于首页，
        // 真正弹出的 GM 模态框为 ConsoleFrame，故白名单放行 ConsoleMenu、拦截 ConsoleFrame。
        private static readonly string[] AllowedAmbientHomeInterfaces = new string[]
        {
            "UIBG",
            "MainUI",
            "Money",
            "RankUI",
            "ConsoleMenu",
            "SysTips",
            "TransparentTips",
            "DropItemTips",
            "NetDelayInfo"
        };

        public static WemobaHomeBgSwitcher Instance;

        private static MainEntryCtrl _activeEntryCtrl;
        private static MainMenuCtrl _activeMenuCtrl;
        private static bool _menuVisibleFlag = false;

        // 反射缓存：零硬编译耦合读取可选 WemobaLanRoomOverlay._panelOpen 与 UIManager._interface
        private static bool _reflectionProbed = false;
        private static FieldInfo _lanOverlayInstanceField = null;
        private static FieldInfo _lanPanelOpenField = null;
        private static FieldInfo _uiMgrDictField = null;

        private int _selectedIndex = 0;
        private string _mountedKey = "";
        private string _loadingKey = "";
        private string _pendingKey = "";
        private bool _dropdownOpen = false;
        private bool _needsUnusedUnload = false;
        private int _unloadNotBeforeFrame = 0;
        private float _nextAllowedUnloadTime = 0f;
        private float _nextEntryScanTime = 0f;

        // 动态中文字体探测缓存
        private Font _detectedCjkFont = null;
        private bool _hasCjkFont = false;
        private float _nextFontProbeTime = 0f;
        private string _lastProbedScene = "";

        // ==================== 供 LanHooks 调用的非泛型静态入口 ====================

        /// <summary>
        /// 供 MainEntryCtrl::LoadMainUIGifConfig() 首部钩子调用：
        /// 若玩家已用 PlayerPrefs 记住背景选择，直接覆盖 MainEntryCtrl.activityPrefabPath 并返回该 key，
        /// 使冷启动首次预加载即 100% 命中玩家上次选中的原版英雄背景（包括原表未开放的 3 张隐藏原版背景）。
        /// </summary>
        public static string ResolveSavedBgKey(string fallbackKey)
        {
            try
            {
                string saved = PlayerPrefs.GetString(PrefsKey, "");
                int idx = FindIndexByKey(saved);
                if (idx >= 0)
                {
                    string validKey = Catalog[idx].Key;
                    MainEntryCtrl.activityPrefabPath = validKey;
                    return validKey;
                }
            }
            catch
            {
            }
            return fallbackKey;
        }

        /// <summary>
        /// 供 MainMenuCtrl::Start() 或显隐钩子调用（对齐任务书签名）。
        /// </summary>
        public static void OnMainMenuShow(MainMenuCtrl ctrl)
        {
            try
            {
                _activeMenuCtrl = ctrl;
                EnsureCreated();
                ApplySavedBackground(ctrl);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBg] OnMainMenuShow error: " + ex);
            }
        }

        /// <summary>
        /// 供 MainMenuCtrl::OnDestroy() 或隐藏钩子调用（对齐任务书签名）。
        /// </summary>
        public static void OnMainMenuHide(MainMenuCtrl ctrl)
        {
            try
            {
                if (_activeMenuCtrl == ctrl)
                {
                    _activeMenuCtrl = null;
                }
                if (Instance != null)
                {
                    Instance._dropdownOpen = false;
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// 供 MainMenuCtrl 侧触发恢复已保存背景（对齐任务书签名）。
        /// </summary>
        public static void ApplySavedBackground(MainMenuCtrl ctrl)
        {
            try
            {
                if (ctrl != null)
                {
                    _activeMenuCtrl = ctrl;
                }
                EnsureCreated();
                if (Instance != null)
                {
                    MainEntryCtrl entry = ResolveActiveMainEntry();
                    if (entry != null && IsHomeEntryActiveForMounting(entry))
                    {
                        _menuVisibleFlag = true;
                        Instance.SyncOrApplyToEntry(entry);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBg] ApplySavedBackground error: " + ex);
            }
        }

        /// <summary>
        /// 供真正的首页背景宿主 MainEntryCtrl::OnShow(object) 尾部钩子调用（主力推荐挂载点）。
        /// </summary>
        public static void OnMainEntryShow(MainEntryCtrl entry)
        {
            try
            {
                _activeEntryCtrl = entry;
                _menuVisibleFlag = true;
                EnsureCreated();
                if (Instance != null && entry != null)
                {
                    Instance.SyncOrApplyToEntry(entry);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBg] OnMainEntryShow error: " + ex);
            }
        }

        /// <summary>
        /// 供 MainEntryCtrl::OnHide(bool) 首部钩子调用。
        /// 注意：PrependVoidCall 在 UIInterface::HideImmediate 执行 gameObj.SetActive(false) 之前触发，
        /// 因此此处必须立即将 _menuVisibleFlag 置为 false 并关闭下拉框，确保退场首帧起立即隐藏 IMGUI 按钮。
        /// </summary>
        public static void OnMainEntryHide(MainEntryCtrl entry)
        {
            try
            {
                _menuVisibleFlag = false;
                if (Instance != null)
                {
                    Instance._dropdownOpen = false;
                }
                if (_activeEntryCtrl == entry)
                {
                    _activeEntryCtrl = null;
                }
            }
            catch
            {
            }
        }

        public static void EnsureCreated()
        {
            if (Instance != null) return;
            GameObject go = new GameObject("__WemobaHomeBgSwitcher__");
            UnityEngine.Object.DontDestroyOnLoad(go);
            Instance = (WemobaHomeBgSwitcher)go.AddComponent(typeof(WemobaHomeBgSwitcher));
        }

        // ==================== MonoBehaviour 生命周期与安全加载状态机 ====================

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                UnityEngine.Object.Destroy(gameObject);
                return;
            }
            Instance = this;
            UnityEngine.Object.DontDestroyOnLoad(gameObject);
            InitSavedSelection();
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void Update()
        {
            // 跨帧延迟回收切换换下的孤立 Texture2D / Material / Mesh：
            // 必须等待至少 2 个完整渲染帧（确保 NGUITools.Destroy 延迟帧末销毁在 C++ 层真正完成）且过节流窗口后再触发
            if (_needsUnusedUnload &&
                string.IsNullOrEmpty(_loadingKey) &&
                Time.frameCount >= _unloadNotBeforeFrame &&
                Time.realtimeSinceStartup >= _nextAllowedUnloadTime)
            {
                _needsUnusedUnload = false;
                _nextAllowedUnloadTime = Time.realtimeSinceStartup + 1.2f;
                try
                {
                    if (ResProxy.Res != null)
                    {
                        ResProxy.Res.UnloadUnusedAssets();
                    }
                    else
                    {
                        Resources.UnloadUnusedAssets();
                    }
                }
                catch
                {
                }
            }

            // 兜底自动绑定：若仅挂载了 EnsureBootstrap / MainMenuCtrl 钩子，在真正处于首页 START_ENTRY 可见态时自动捕获 MainEntryCtrl
            if ((_activeEntryCtrl == null || _activeEntryCtrl.gameObject == null || !_activeEntryCtrl.gameObject.activeInHierarchy) &&
                Time.realtimeSinceStartup >= _nextEntryScanTime)
            {
                _nextEntryScanTime = Time.realtimeSinceStartup + 0.5f;
                if (IsTopEntryStrictlyHome())
                {
                    MainEntryCtrl found = ResolveActiveMainEntry();
                    if (found != null && found.gameObject != null && found.gameObject.activeInHierarchy)
                    {
                        _activeEntryCtrl = found;
                        _menuVisibleFlag = true;
                        SyncOrApplyToEntry(found);
                    }
                }
            }
        }

        private void InitSavedSelection()
        {
            string saved = "";
            try
            {
                saved = PlayerPrefs.GetString(PrefsKey, "");
            }
            catch
            {
            }

            int idx = FindIndexByKey(saved);
            if (idx >= 0)
            {
                _selectedIndex = idx;
                return;
            }

            int curIdx = FindIndexByKey(MainEntryCtrl.activityPrefabPath);
            _selectedIndex = (curIdx >= 0) ? curIdx : 0;
        }

        private static int FindIndexByKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return -1;
            string trimmed = key.Trim();
            for (int i = 0; i < Catalog.Length; i++)
            {
                if (string.Equals(Catalog[i].Key, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private static bool IsTopEntryStrictlyHome()
        {
            if (BattleUitls.CurrentBattle != null)
            {
                return false;
            }
            string scene = Application.loadedLevelName ?? "";
            if (scene != "mainmenu")
            {
                return false;
            }
            UIEntryMgr entryMgr = UIEntryMgr.Instance;
            if (entryMgr == null)
            {
                return false;
            }
            UIEntryLogic curLogic = entryMgr.CurrentEntryLogic;
            if (curLogic == null || curLogic.EntryFun != UIEntryFun.START_ENTRY || curLogic.IsHide || curLogic.IsExit)
            {
                return false;
            }
            return true;
        }

        private static bool IsHomeEntryActiveForMounting(MainEntryCtrl entry)
        {
            if (!_menuVisibleFlag)
            {
                return false;
            }
            if (!IsTopEntryStrictlyHome())
            {
                return false;
            }
            if (entry == null || entry.gameObject == null || !entry.gameObject.activeInHierarchy)
            {
                return false;
            }
            return true;
        }

        private static MainEntryCtrl ResolveActiveMainEntry()
        {
            if (_activeEntryCtrl != null && _activeEntryCtrl.gameObject != null && _activeEntryCtrl.gameObject.activeInHierarchy)
            {
                return _activeEntryCtrl;
            }
            try
            {
                MainEntryCtrl found = UnityEngine.Object.FindObjectOfType(typeof(MainEntryCtrl)) as MainEntryCtrl;
                if (found != null && found.gameObject != null && found.gameObject.activeInHierarchy)
                {
                    _activeEntryCtrl = found;
                    return found;
                }
            }
            catch
            {
            }
            return null;
        }

        private void SyncOrApplyToEntry(MainEntryCtrl entry)
        {
            if (entry == null || entry.gameObject == null) return;

            string saved = "";
            try
            {
                saved = PlayerPrefs.GetString(PrefsKey, "");
            }
            catch
            {
            }

            int savedIdx = FindIndexByKey(saved);
            if (savedIdx < 0)
            {
                // 玩家尚未手动选过背景：同步识别当前已挂载的原版背景，不无故打断首次展示
                int existingIdx = FindIndexByKey(MainEntryCtrl.activityPrefabPath);
                if (existingIdx < 0 && entry.activityObj != null)
                {
                    existingIdx = GuessIndexFromInstanceName(entry.activityObj.name);
                }
                if (existingIdx >= 0)
                {
                    _selectedIndex = existingIdx;
                    _mountedKey = Catalog[existingIdx].Key;
                }
                return;
            }

            _selectedIndex = savedIdx;
            string desiredKey = Catalog[savedIdx].Key;

            // 判断当前 entry.activityObj 是否已经是目标英雄背景
            if (entry.activityObj != null)
            {
                if (string.Equals(_mountedKey, desiredKey, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                int mountedIdx = GuessIndexFromInstanceName(entry.activityObj.name);
                if (mountedIdx == savedIdx && string.Equals(MainEntryCtrl.activityPrefabPath, desiredKey, StringComparison.OrdinalIgnoreCase))
                {
                    _mountedKey = desiredKey;
                    return;
                }
            }

            // 若此前异步加载完成时玩家恰在子界面，MainEntryCtrl.activityPrefab 已预备好目标预制体，返回首页时直接同步挂载！
            if (MainEntryCtrl.activityPrefab != null &&
                string.Equals(MainEntryCtrl.activityPrefabPath, desiredKey, StringComparison.OrdinalIgnoreCase) &&
                IsHomeEntryActiveForMounting(entry))
            {
                MountPrefabToEntry(entry, MainEntryCtrl.activityPrefab, desiredKey);
                return;
            }

            RequestSwitchToKey(desiredKey, false);
        }

        private static int GuessIndexFromInstanceName(string objName)
        {
            if (string.IsNullOrEmpty(objName)) return -1;
            string clean = objName.Replace("(Clone)", "").Trim();
            return FindIndexByKey(clean);
        }

        private void SelectBackgroundByIndex(int index)
        {
            if (index < 0 || index >= Catalog.Length) return;
            _selectedIndex = index;
            string key = Catalog[index].Key;

            try
            {
                PlayerPrefs.SetString(PrefsKey, key);
                PlayerPrefs.Save();
            }
            catch
            {
            }

            RequestSwitchToKey(key, true);
        }

        private void CycleNextBackground()
        {
            int next = (_selectedIndex + 1) % Catalog.Length;
            SelectBackgroundByIndex(next);
        }

        private void RequestSwitchToKey(string targetKey, bool forceReloadIfSame)
        {
            if (string.IsNullOrEmpty(targetKey)) return;

            MainEntryCtrl entry = ResolveActiveMainEntry();
            if (!forceReloadIfSame &&
                entry != null &&
                entry.activityObj != null &&
                string.Equals(_mountedKey, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // 正在异步加载中：严格记录或清空 _pendingKey（修复 A -> B -> A 快速连点时旧 _pendingKey=B 未清除的竞态覆盖缺陷）
            if (!string.IsNullOrEmpty(_loadingKey))
            {
                if (string.Equals(_loadingKey, targetKey, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingKey = "";
                }
                else
                {
                    _pendingKey = targetKey;
                }
                return;
            }

            if (ResProxy.Res == null)
            {
                return;
            }

            _loadingKey = targetKey;
            _pendingKey = "";
            MainEntryCtrl.activityPrefabPath = targetKey;
            // 调用非泛型 ResMgrInterface::Load(string, ResProxy.OnFinshInterface)
            ResProxy.Res.Load(targetKey, this);
        }

        private void ScheduleDelayedUnusedUnload()
        {
            _needsUnusedUnload = true;
            int minFrame = Time.frameCount + 2;
            if (_unloadNotBeforeFrame < minFrame)
            {
                _unloadNotBeforeFrame = minFrame;
            }
            float minTime = Time.realtimeSinceStartup + 0.35f;
            if (_nextAllowedUnloadTime < minTime)
            {
                _nextAllowedUnloadTime = minTime;
            }
        }

        private void MountPrefabToEntry(MainEntryCtrl entry, GameObject newPrefab, string resolvedKey)
        {
            if (entry == null || entry.gameObject == null || newPrefab == null) return;

            GameObject oldObj = entry.activityObj;
            entry.activityObj = null;
            if (oldObj != null)
            {
                // 先脱离父节点并失活，确保 NGUI fHomePagePanel 重建 DrawCall 时彻底断开旧材质/贴图引用
                oldObj.transform.parent = null;
                oldObj.SetActive(false);
                NGUITools.Destroy(oldObj);
            }

            GameObject inst = NGUITools.AddChild(entry.gameObject, newPrefab);
            if (inst != null)
            {
                inst.name = resolvedKey;
            }
            entry.activityObj = inst;
            _mountedKey = resolvedKey;

            // 立即刷新首页 UIPanel DrawCall 顺序，保证新背景层级正确渲染在底层
            entry.ForceDrawCall();

            // 跨帧延迟释放上一张背景孤立的 Texture2D / Material / Mesh
            ScheduleDelayedUnusedUnload();
        }

        /// <summary>
        /// ResProxy.OnFinshInterface 回调：ResMgr::LoadResSync 在回调前已对 ABItemMgr 执行 DelRef()。
        /// </summary>
        public void OnLoadFinish(ResProxy.ErrorCode eCode, string name, UnityEngine.Object obj)
        {
            string finishedKey = _loadingKey;
            _loadingKey = "";

            string desiredKey = (_selectedIndex >= 0 && _selectedIndex < Catalog.Length)
                ? Catalog[_selectedIndex].Key
                : "";
            string nextPending = _pendingKey;
            _pendingKey = "";

            try
            {
                string resolvedKey = !string.IsNullOrEmpty(name) ? name.Trim() : finishedKey;
                GameObject newPrefab = (eCode == ResProxy.ErrorCode.NoError) ? (obj as GameObject) : null;

                // 竞态防护 1：若加载途中玩家已快速连点切换到更新的目标背景（nextPending 或 desiredKey 与本次回调不同），
                // 绝不实例化本次过期的旧背景预制体（避免闪帧覆盖与无谓 DrawCall 重建），仅标记闲置资源待回收并立即发起最新请求！
                bool superseded = (!string.IsNullOrEmpty(nextPending) &&
                                   !string.Equals(nextPending, resolvedKey, StringComparison.OrdinalIgnoreCase)) ||
                                  (!string.IsNullOrEmpty(desiredKey) &&
                                   !string.IsNullOrEmpty(resolvedKey) &&
                                   !string.Equals(desiredKey, resolvedKey, StringComparison.OrdinalIgnoreCase));

                if (superseded)
                {
                    if (obj != null)
                    {
                        ScheduleDelayedUnusedUnload();
                    }
                }
                else if (newPrefab != null && !string.IsNullOrEmpty(resolvedKey))
                {
                    MainEntryCtrl.activityPrefab = newPrefab;
                    MainEntryCtrl.activityPrefabPath = resolvedKey;

                    // 竞态防护 2：加载完成时必须核验玩家当前仍处于首页 START_ENTRY 激活态；
                    // 若加载途中已切离首页进入对战模式/房间面板/英雄/商城等子界面，仅缓存 activityPrefab 而不向场景挂出实例，
                    // 等玩家退回首页触发 OnMainEntryShow -> SyncOrApplyToEntry 时再安全挂载！
                    MainEntryCtrl entry = ResolveActiveMainEntry();
                    if (entry != null && IsHomeEntryActiveForMounting(entry))
                    {
                        MountPrefabToEntry(entry, newPrefab, resolvedKey);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaHomeBg] OnLoadFinish error: " + ex);
            }

            string followUpKey = !string.IsNullOrEmpty(nextPending) ? nextPending : desiredKey;
            if (!string.IsNullOrEmpty(followUpKey) &&
                !string.Equals(followUpKey, _mountedKey, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(followUpKey, MainEntryCtrl.activityPrefabPath, StringComparison.OrdinalIgnoreCase))
            {
                RequestSwitchToKey(followUpKey, true);
            }
        }

        // ==================== 严苛首页主界面可见性判定 ====================

        private bool IsHomeMainScreenStrictlyVisible()
        {
            // 1. 仅在 mainmenu 场景、非局内战斗、且 UIEntryMgr 顶层正处于 START_ENTRY 未被 Hide/Exit 时显示
            if (!IsTopEntryStrictlyHome())
            {
                return false;
            }

            // 2. MainEntryCtrl::OnHide 首部钩子一旦触发（包括退场动画期间 SetActive(false) 尚未执行时），立即隐藏不残留
            MainEntryCtrl entry = ResolveActiveMainEntry();
            if (entry == null || entry.gameObject == null || !entry.gameObject.activeInHierarchy)
            {
                return false;
            }
            if (!_menuVisibleFlag)
            {
                return false;
            }

            // 3. 若绑定了左上角 MainMenuCtrl，校验其同样处于激活可见态
            if (_activeMenuCtrl != null && _activeMenuCtrl.gameObject != null && !_activeMenuCtrl.gameObject.activeInHierarchy)
            {
                return false;
            }

            // 4. 过滤首页内自带抽屉浮层（右下备战浮层 bzBg、左侧排行榜展开态 RankDetail）
            if (entry.bzBg != null && entry.bzBg.activeInHierarchy)
            {
                return false;
            }
            if (IsRankDrawerExpanded())
            {
                return false;
            }

            // 5. 过滤任何非裸首页常驻的 UIManager 界面与模态弹窗
            // （全面覆盖原版房间面板 UI_PVPTeamPanel / PVPTeamPanelCtrl、加房弹窗 PVPRoomTips / PVPRoomTipsCtrl、
            //   PVPRoomWait、MessageBox、ConsoleFrame、ChatPanel、签到/活动/公告/头像信息/设置及全部子界面）
            if (IsLanOverlayWindowOpen())
            {
                return false;
            }
            if (IsAnyNonHomeInterfaceOpen())
            {
                return false;
            }

            return true;
        }

        private static bool IsRankDrawerExpanded()
        {
            try
            {
                RankMainUICtrl rank = RankMainUICtrl.Instance;
                if (rank != null &&
                    rank.RankDetail != null &&
                    rank.RankDetail.gameObject != null &&
                    rank.RankDetail.gameObject.activeInHierarchy)
                {
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool IsAllowedAmbientHomeInterface(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            for (int i = 0; i < AllowedAmbientHomeInterfaces.Length; i++)
            {
                if (string.Equals(AllowedAmbientHomeInterfaces[i], key, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static void EnsureReflectionProbed()
        {
            if (_reflectionProbed) return;
            _reflectionProbed = true;
            try
            {
                // 动态按名探测，避免与 client-patch 中 WemobaLanRoomOverlay 产生硬编译耦合
                Type overlayType = Assembly.GetExecutingAssembly().GetType("WemobaLan.WemobaLanRoomOverlay", false);
                if (overlayType != null)
                {
                    _lanOverlayInstanceField = overlayType.GetField(
                        "Instance",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic
                    );
                    _lanPanelOpenField = overlayType.GetField(
                        "_panelOpen",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
                    );
                }
            }
            catch
            {
            }
            try
            {
                _uiMgrDictField = typeof(UIManager).GetField(
                    "_interface",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
                );
            }
            catch
            {
            }
        }

        private static bool IsLanOverlayWindowOpen()
        {
            EnsureReflectionProbed();
            try
            {
                if (_lanOverlayInstanceField != null && _lanPanelOpenField != null)
                {
                    object overlay = _lanOverlayInstanceField.GetValue(null);
                    if (overlay != null)
                    {
                        object val = _lanPanelOpenField.GetValue(overlay);
                        if (val is bool && (bool)val)
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool IsAnyNonHomeInterfaceOpen()
        {
            EnsureReflectionProbed();
            try
            {
                UIManager mgr = UIManager.Instance;
                if (mgr == null || _uiMgrDictField == null) return false;
                System.Collections.IDictionary dict = _uiMgrDictField.GetValue(mgr) as System.Collections.IDictionary;
                if (dict == null) return false;

                foreach (System.Collections.DictionaryEntry de in dict)
                {
                    string key = de.Key as string;
                    if (IsAllowedAmbientHomeInterface(key))
                    {
                        continue;
                    }
                    UIInterface ui = de.Value as UIInterface;
                    if (ui != null && ui.go != null && ui.go.activeInHierarchy)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        // ==================== 动态中文字体探测与 ASCII 优雅降级 ====================

        private void ProbeDynamicCjkFontIfNeeded(string currentScene)
        {
            if (_hasCjkFont && _detectedCjkFont != null)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (currentScene == _lastProbedScene && now < _nextFontProbeTime)
            {
                return;
            }
            _lastProbedScene = currentScene ?? "";
            _nextFontProbeTime = now + 2.0f;

            try
            {
                UnityEngine.Object[] uiFonts = Resources.FindObjectsOfTypeAll(typeof(UIFont));
                if (uiFonts != null)
                {
                    for (int i = 0; i < uiFonts.Length; i++)
                    {
                        UIFont uf = uiFonts[i] as UIFont;
                        if (uf != null && IsUsableChineseDynamicFont(uf.dynamicFont))
                        {
                            _detectedCjkFont = uf.dynamicFont;
                            _hasCjkFont = true;
                            return;
                        }
                    }
                }

                UnityEngine.Object[] uiLabels = Resources.FindObjectsOfTypeAll(typeof(UILabel));
                if (uiLabels != null)
                {
                    for (int i = 0; i < uiLabels.Length; i++)
                    {
                        UILabel lbl = uiLabels[i] as UILabel;
                        if (lbl != null && IsUsableChineseDynamicFont(lbl.trueTypeFont))
                        {
                            _detectedCjkFont = lbl.trueTypeFont;
                            _hasCjkFont = true;
                            return;
                        }
                    }
                }

                UnityEngine.Object[] allFonts = Resources.FindObjectsOfTypeAll(typeof(Font));
                if (allFonts != null)
                {
                    for (int i = 0; i < allFonts.Length; i++)
                    {
                        Font f = allFonts[i] as Font;
                        if (IsUsableChineseDynamicFont(f))
                        {
                            _detectedCjkFont = f;
                            _hasCjkFont = true;
                            return;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static bool IsUsableChineseDynamicFont(Font f)
        {
            if (f == null) return false;
            try
            {
                string nm = (f.name ?? "").Trim().ToLowerInvariant();
                if (nm == "arial" || nm == "arial bold")
                {
                    return false;
                }

                bool candidate = f.dynamic ||
                                 nm.Contains("fz") ||
                                 nm.Contains("hei") ||
                                 nm.Contains("yahei") ||
                                 nm.Contains("song") ||
                                 nm.Contains("kai") ||
                                 nm.Contains("yuan") ||
                                 nm.Contains("droid") ||
                                 nm.Contains("noto") ||
                                 nm.Contains("cjk") ||
                                 nm.Contains("han") ||
                                 nm.Contains("cn") ||
                                 nm.Contains("zh");
                if (!candidate)
                {
                    return false;
                }

                f.RequestCharactersInTexture("背景切换极光女神雅典娜圣战精灵暗影舞者拉斐尔小师妹功夫地精兽人关闭", 18);
                return f.HasCharacter('背') && f.HasCharacter('神');
            }
            catch
            {
                return false;
            }
        }

        private string T(string zh, string ascii)
        {
            return (_hasCjkFont && _detectedCjkFont != null) ? zh : ascii;
        }

        // ==================== 纯物理像素 IMGUI 渲染（Matrix4x4.identity，零 BeginArea） ====================

        private void OnGUI()
        {
            if (!IsHomeMainScreenStrictlyVisible())
            {
                _dropdownOpen = false;
                return;
            }

            int swInt = Screen.width > 0 ? Screen.width : 1280;
            int shInt = Screen.height > 0 ? Screen.height : 720;
            float sw = (float)swInt;
            float sh = (float)shInt;

            ProbeDynamicCjkFontIfNeeded("mainmenu");

            Matrix4x4 prevMatrix = GUI.matrix;
            Color prevBg = GUI.backgroundColor;
            Color prevContent = GUI.contentColor;

            Font oldSkinFont = GUI.skin.font;
            Font oldBtnFontObj = GUI.skin.button.font;
            Font oldBoxFontObj = GUI.skin.box.font;
            Font oldLblFontObj = GUI.skin.label.font;

            int oldBtnFontSize = GUI.skin.button.fontSize;
            int oldBoxFontSize = GUI.skin.box.fontSize;
            int oldLblFontSize = GUI.skin.label.fontSize;

            // 铁律：强制物理像素单位矩阵，绝不使用 GUI.matrix 缩放或 GUILayout.BeginArea
            GUI.matrix = Matrix4x4.identity;

            try
            {
                if (_hasCjkFont && _detectedCjkFont != null)
                {
                    GUI.skin.font = _detectedCjkFont;
                    GUI.skin.button.font = _detectedCjkFont;
                    GUI.skin.box.font = _detectedCjkFont;
                    GUI.skin.label.font = _detectedCjkFont;
                }

                // 按物理屏幕高度线性折算整数像素字号（720p -> 18px, 1080p -> 27px, 1368p -> 34px）
                int btnFontPx = Mathf.Clamp(Mathf.RoundToInt(sh * 0.0245f), 13, 38);
                int titleFontPx = Mathf.Clamp(Mathf.RoundToInt(sh * 0.0255f), 14, 40);
                GUI.skin.button.fontSize = btnFontPx;
                GUI.skin.box.fontSize = titleFontPx;
                GUI.skin.label.fontSize = btnFontPx;
                GUI.contentColor = Color.white;

                // 顶部栏中左空白安全区定位：
                // 在 1280x720 (x=327..548, y=5..48) 与魅族 3192x1368 (x=1002..1422, y=10..91) 下均严格处于
                // 左上角玩家头像框 (RoleHead) 右侧与顶栏右半区货币/活动按钮左侧之间的纯空白安全带，零遮挡。
                float lanScale = sh / 540f;
                if (lanScale < 1f) lanScale = 1f;
                float lanBtnLeftPx = sw * 0.5f - 62f * lanScale;

                float topY = Mathf.Round(4f * lanScale);
                float barH = Mathf.Round(32f * lanScale);
                float gapPx = Mathf.Max(4f, Mathf.Round(sh * 0.008f));
                float nextBtnW = Mathf.Round(sh * 0.054f);
                float mainBtnW = Mathf.Round(sh * 0.245f);

                float groupTotalW = mainBtnW + gapPx + nextBtnW;
                float minSafeLeftPx = Mathf.Max(Mathf.Round(sw * 0.215f), Mathf.Round(sh * 0.37f));
                float mainBtnX = Mathf.Round(lanBtnLeftPx - gapPx * 1.5f - groupTotalW);
                if (mainBtnX < minSafeLeftPx)
                {
                    // 窄屏安全兜底：移至左侧头像下方、排行榜抽屉上方的纯空白安全区
                    mainBtnX = Mathf.Round(Mathf.Max(sw * 0.042f, 16f));
                    topY = Mathf.Round(sh * 0.145f);
                }
                float nextBtnX = mainBtnX + mainBtnW + gapPx;

                BgItem curItem = Catalog[_selectedIndex];
                bool isBusy = !string.IsNullOrEmpty(_loadingKey);

                string mainLabel;
                if (isBusy)
                {
                    mainLabel = T("背景加载中...", "BG LOADING...");
                }
                else
                {
                    string arrow = _dropdownOpen ? " [-]" : " [+]";
                    mainLabel = T("背景:" + curItem.ZhShort + arrow, "BG:" + curItem.AsciiShort + arrow);
                }

                GUI.backgroundColor = _dropdownOpen
                    ? new Color(0.18f, 0.58f, 0.42f, 0.96f)
                    : new Color(0.14f, 0.26f, 0.46f, 0.94f);
                if (GUI.Button(new Rect(mainBtnX, topY, mainBtnW, barH), mainLabel))
                {
                    _dropdownOpen = !_dropdownOpen;
                }

                // 一键顺切下一张快捷小按钮 [>]
                GUI.backgroundColor = new Color(0.22f, 0.44f, 0.78f, 0.94f);
                string nextLabel = T("换>", ">>");
                if (GUI.Button(new Rect(nextBtnX, topY, nextBtnW, barH), nextLabel))
                {
                    CycleNextBackground();
                }

                // 展开 10 张原版英雄背景点选面板（2 列 x 5 行纯物理像素绝对坐标网格，零 ScrollView / 零 BeginArea）
                if (_dropdownOpen)
                {
                    DrawPhysicalPixelDropdown(sw, sh, mainBtnX, topY + barH + gapPx);
                }
            }
            finally
            {
                GUI.skin.font = oldSkinFont;
                GUI.skin.button.font = oldBtnFontObj;
                GUI.skin.box.font = oldBoxFontObj;
                GUI.skin.label.font = oldLblFontObj;

                GUI.skin.button.fontSize = oldBtnFontSize;
                GUI.skin.box.fontSize = oldBoxFontSize;
                GUI.skin.label.fontSize = oldLblFontSize;

                GUI.backgroundColor = prevBg;
                GUI.contentColor = prevContent;
                GUI.matrix = prevMatrix;
            }
        }

        private void DrawPhysicalPixelDropdown(float sw, float sh, float anchorX, float anchorY)
        {
            float pad = Mathf.Round(sh * 0.018f);
            float gap = Mathf.Round(sh * 0.012f);
            float headerH = Mathf.Round(sh * 0.056f);
            float cellW = Mathf.Round(sh * 0.275f);
            float cellH = Mathf.Round(sh * 0.062f);

            int cols = 2;
            int rows = (Catalog.Length + cols - 1) / cols; // 5 行

            float panelW = pad * 2f + cellW * cols + gap * (cols - 1);
            float panelH = pad * 2f + headerH + gap + rows * cellH + (rows - 1) * gap;

            float panelX = anchorX;
            float maxPanelX = sw - panelW - Mathf.Round(sw * 0.04f);
            if (panelX > maxPanelX) panelX = maxPanelX;
            if (panelX < pad) panelX = pad;

            float panelY = anchorY;
            if (panelY + panelH > sh - pad)
            {
                panelY = Mathf.Max(pad, sh - panelH - pad);
            }

            Rect panelRect = new Rect(panelX, panelY, panelW, panelH);
            GUI.backgroundColor = new Color(0.05f, 0.09f, 0.16f, 0.97f);
            GUI.contentColor = Color.white;
            GUI.Box(panelRect, "");

            // 标题与右上角关闭按钮（全部基于屏幕绝对物理像素坐标）
            float closeW = Mathf.Round(sh * 0.105f);
            float closeH = Mathf.Round(sh * 0.048f);
            Rect titleRect = new Rect(panelX + pad, panelY + pad * 0.75f, panelW - pad * 2f - closeW - gap, headerH);
            GUI.Label(titleRect, T("选择首页原版英雄动态背景 (10款)", "ORIGINAL HERO BACKGROUNDS (10)"));

            GUI.backgroundColor = new Color(0.56f, 0.18f, 0.20f, 0.96f);
            Rect closeRect = new Rect(panelX + panelW - pad - closeW, panelY + pad * 0.7f, closeW, closeH);
            if (GUI.Button(closeRect, T("关闭", "CLOSE")))
            {
                _dropdownOpen = false;
                return;
            }

            float gridStartY = panelY + pad + headerH + gap * 0.5f;
            for (int i = 0; i < Catalog.Length; i++)
            {
                int r = i / cols;
                int c = i % cols;
                float cx = panelX + pad + c * (cellW + gap);
                float cy = gridStartY + r * (cellH + gap);

                bool isSelected = (i == _selectedIndex);
                GUI.backgroundColor = isSelected
                    ? new Color(0.16f, 0.66f, 0.40f, 0.98f)
                    : new Color(0.18f, 0.28f, 0.44f, 0.94f);
                GUI.contentColor = Color.white;

                string itemText = T(Catalog[i].ZhFull, Catalog[i].AsciiFull);
                if (isSelected)
                {
                    itemText = "* " + itemText;
                }

                if (GUI.Button(new Rect(cx, cy, cellW, cellH), itemText))
                {
                    SelectBackgroundByIndex(i);
                    _dropdownOpen = false;
                    return;
                }
            }
        }
    }
}
