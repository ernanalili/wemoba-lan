using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MAMI;
using MAMI_Logic;
using MOBAProtocol;
using Moba;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// PVE Campaign, Challenge Mode, and Lobby Cleanup runtime module.
    /// Zero OnGUI, zero generic MethodSpec, zero System.Core/LINQ.
    /// </summary>
    public static class WemobaSingleplayerCampaign
    {
        private const string AdventureStarsPrefPrefix = "Wemoba.AdventureStars.v1.";
        private const string ChallengeBestFloorPrefKey = "Wemoba.ChallengeBestFloor.v1";
        private const string ChallengeWeekFloorPrefKey = "Wemoba.ChallengeWeekFloor.v1";
        private const string ChallengeJumpTargetPrefKey = "Wemoba.ChallengeJumpTarget.v1";
        private const string ChallengeJumpExpPrefKey = "Wemoba.ChallengeJumpExp.v1";
        private const string OfflineAllyAfkCountPrefKey = "Wemoba.OfflineAllyAfkCount.v1";

        private static readonly int[] ChallengeJumpPresets = new int[] { 0, 26, 10, 19, 25, 31 };
        private static int _challengeJumpStartFloor = 0;
        private static bool _offlineChallengeJumpPending = false;
        private static UILabel _challengeJumpBtnLabel = null;

        private static int _cachedOfflineAllyAfkCount = -1;
        private static int _allyAfkAppliedBattleStamp = 0;
        private static readonly int[] _allyAfkActorIds = new int[5];
        private static int _allyAfkActorCount = 0;
        private static UILabel _settingsAllyAfkLabel = null;

        private static readonly string[] CleanBotNames = new string[64]
        {
            "星辰剑圣", "暗夜猎手", "苍穹法神", "疾风剑豪", "寒冰射手", "烈焰战神", "雷霆领主", "圣光骑士",
            "幽影刺客", "破晓先锋", "碧海潮生", "赤焰狂徒", "青霜剑客", "紫电龙吟", "墨染山河", "白衣卿相",
            "凌霄战将", "九天玄女", "沧海孤舟", "霜雪明月", "逐风少年", "断罪天使", "天启守望", "炽天使翼",
            "星河漫步", "孤星逐月", "剑指苍穹", "傲世凌云", "踏雪无痕", "御风而行", "龙啸九天", "凤舞霜华",
            "落霞孤鹜", "秋水长天", "明镜止水", "清风徐来", "浮生若梦", "云卷云舒", "山河故人", "烟雨江南",
            "长风破浪", "直挂云帆", "铁血丹心", "浩气长存", "紫气东来", "青莲剑仙", "太虚真人", "玄冥使者",
            "星陨裂空", "极光守卫", "幻影魔导", "风暴之眼", "磐石巨盾", "银月游侠", "绯红女巫", "苍狼啸月",
            "金戈铁马", "气吞万里", "百步穿杨", "一骑当千", "所向披靡", "锐不可当", "超神之路", "王者归来"
        };

        private static readonly UIEntryFun[] DeadMainEntryFuns = new UIEntryFun[]
        {
            UIEntryFun.MALL_ENTRY,
            UIEntryFun.CHEST_ENTRY,
            UIEntryFun.VIPRECHARGE_ENTRY,
            UIEntryFun.BUYGOLD,
            UIEntryFun.FRIENDS_ENTRY,
            UIEntryFun.LEAGUE_SYSTEM,
            UIEntryFun.GILD_ENTRY,
            UIEntryFun.WCG_SYSTEM,
            UIEntryFun.OBMainEntry,
            UIEntryFun.SIGN_ENTRY,
            UIEntryFun.SEVENSIGN_ENTRY,
            UIEntryFun.NEWSIGN,
            UIEntryFun.MAILBOX_ENTRY,
            UIEntryFun.TASK_ENTRY,
            UIEntryFun.ACTIVE_ENTRY,
            UIEntryFun.GROW_ENTRY,
            UIEntryFun.Shop_Tz_ENTRY,
            UIEntryFun.Shop_Arena_ENTRY
        };

        private static bool _botPoolSanitized;

        // PVE MOBA campaign runtime state
        private static PVEMobaBattle _pveMobaBattle;
        private static PVCSpawnMgr _pveMobaSpawnMgr;
        private static bool _pveMobaSettled;

        // Protect-friendly adventure actors (bPlayType == 3)
        private static Battle _protectBattleRef;
        private static readonly List<BattleActor> _protectFriendlyActors = new List<BattleActor>(4);

        // PVE SingleBattle spawner rescue state (zero-patcher hotfix for TOWER/HOME/SPELLFIELD & invincible launchers)
        private static PVESingleBattle _repairedSpawnBattle;
        private static bool[][] _repairedBatchFlags;
        private static readonly List<BattleActor> _stageEnemyHomes = new List<BattleActor>(2);

        // Challenge mode stratified stage cache
        private static bool _challengeStagesLoaded;
        private static readonly List<int> _challengeNormalStages = new List<int>();
        private static readonly List<int> _challengeBossStages = new List<int>();
        private static readonly List<int> _challengeRocketStages = new List<int>();
        private static readonly List<int> _challengeAllStages = new List<int>();

        // ------------------------------------------------------------------
        // 1. Bot Name Pool Sanitization
        // ------------------------------------------------------------------

        public static void SanitizeBotNamePool()
        {
            if (_botPoolSanitized)
            {
                return;
            }
            try
            {
                FieldInfo field = typeof(GodxBotRoster).GetField(
                    "pool",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (field != null)
                {
                    string[] copy = new string[CleanBotNames.Length];
                    Array.Copy(CleanBotNames, copy, CleanBotNames.Length);
                    field.SetValue(null, copy);
                    _botPoolSanitized = true;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] SanitizeBotNamePool failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 2. Lobby Dead Button Cleanup & School Entry Intercept
        // ------------------------------------------------------------------

        public static void CleanMainEntryDeadButtons(MainEntryCtrl ctrl)
        {
            try
            {
                if (ctrl != null)
                {
                    SetActiveSafe(ctrl.ActiveObj, false);
                    SetActiveSafe(ctrl.gildTeamBtn, false);
                    GameObject money = UIManager.Instance.GetInterface("Money");
                    if (money != null) LanHooks.FixMoneyBarOverflow(money.GetComponent(typeof(MoneyBarCtrl)) as MoneyBarCtrl);
                }

                UnityEngine.Object[] entries = UnityEngine.Object.FindObjectsOfType(typeof(EntryUI));
                if (entries != null)
                {
                    for (int i = 0; i < entries.Length; i++)
                    {
                        EntryUI entry = entries[i] as EntryUI;
                        if (entry != null && IsDeadMainEntry(entry.MainEntry))
                        {
                            SetActiveSafe(entry.gameObject, false);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] CleanMainEntryDeadButtons failed: " + ex.Message);
            }
        }

        public static void CleanQualifyingDeadButtons(QualifyingSystemCtrl ctrl)
        {
            if (ctrl == null)
            {
                return;
            }
            try
            {
                SetActiveSafe(ctrl.doubleSmallBtn, false);
                SetActiveSafe(ctrl.pentaSmallBtn, false);
                SetActiveSafe(ctrl.doubleBigBtn, false);
                SetActiveSafe(ctrl.pentaBigBtn, false);
                if (ctrl.smallPentaLeftTimeLb != null)
                {
                    SetActiveSafe(ctrl.smallPentaLeftTimeLb.gameObject, false);
                }
                if (ctrl.bigPentaLeftTimeLb != null)
                {
                    SetActiveSafe(ctrl.bigPentaLeftTimeLb.gameObject, false);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] CleanQualifyingDeadButtons failed: " + ex.Message);
            }
        }

        public static bool InterceptSchoolEntryClick()
        {
            try
            {
                bool entered = WemobaOfflineCustomRoom.EnterFromLobby(1902, 3);
                WemobaPracticeSandbox.IsSandboxSession = true;
                WemobaPracticeSandbox.AutoOpenOnBattleStart = true;

                if (entered)
                {
                    WemobaOfflineCustomRoom.RefreshActiveTeamPanelIfOpen();
                    return true;
                }

                TipsMgr.ShowSysTips("已开启5v5单机自由训练营", null, string.Empty);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] InterceptSchoolEntryClick failed: " + ex.Message);
                return true;
            }
        }

        // Repurpose dead MallObj ("商店") on ChallengePanelCtrl into a real offline "跳关设置" toggle
        // synced directly with native ChallengeJumpProp (wareId 505) & ChallengeJumpFXPage.
        public static void OnChallengePanelShow(ChallengePanelCtrl ctrl)
        {
            RestoreChallengeProgressOffline();
            if (ctrl == null || ctrl.MallObj == null)
            {
                return;
            }
            try
            {
                ctrl.MallObj.SetActive(true);
                UIButton uiBtn = ctrl.MallObj.GetComponent(typeof(UIButton)) as UIButton;
                if (uiBtn != null && uiBtn.onClick != null)
                {
                    uiBtn.onClick.Clear();
                }
                _challengeJumpBtnLabel = ctrl.MallObj.GetComponentInChildren(typeof(UILabel)) as UILabel;
                UpdateChallengeJumpButtonLabel();
                UIEventListener ev = UIEventListener.Get(ctrl.MallObj);
                if (ev != null)
                {
                    ev.onClick = new UIEventListener.VoidDelegate(OnChallengeJumpToggleClicked);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] OnChallengePanelShow failed: " + ex.Message);
            }
        }

        private static int GetSavedChallengeJumpTarget()
        {
            int val = PlayerPrefs.GetInt(ChallengeJumpTargetPrefKey, 0);
            if (val < 0) val = 0;
            if (val > 36) val = 36;
            return val;
        }

        private static void UpdateChallengeJumpButtonLabel()
        {
            if (_challengeJumpBtnLabel == null) return;
            int target = GetSavedChallengeJumpTarget();
            _challengeJumpBtnLabel.text = (target > 1) ? ("跳关:" + target + "关") : "跳关:未开";
        }

        private static int EnsureOfflineChallengeJumpExpiration()
        {
            int nowSec = (int)SignCache.GetTime();
            int exp = PlayerPrefs.GetInt(ChallengeJumpExpPrefKey, 0);
            if (exp <= nowSec + 3600)
            {
                exp = nowSec + 604800; // 7 days validity relative to SignCache.GetTime()
                PlayerPrefs.SetInt(ChallengeJumpExpPrefKey, exp);
                PlayerPrefs.Save();
            }
            if (ChallengeDataCache.RoleChallengeInfo != null &&
                ChallengeDataCache.RoleChallengeInfo.stJumpItemInfo != null)
            {
                ChallengeDataCache.RoleChallengeInfo.stJumpItemInfo.iExpirationTime = exp;
            }
            return exp;
        }

        private static uint ResolveChallengeJumpWareId()
        {
            try
            {
                List<WareDescCompress> list = BagCache.GetWareTypeConfigListByType(17);
                if (list != null && list.Count > 0 && list[0] != null && list[0].dwID != 0u)
                {
                    return list[0].dwID;
                }
            }
            catch
            {
            }
            return 505u;
        }

        private static void OnChallengeJumpToggleClicked(GameObject go)
        {
            try
            {
                int cur = GetSavedChallengeJumpTarget();
                int nextIdx = 1; // Default first click straight to stage 26!
                for (int i = 0; i < ChallengeJumpPresets.Length; i++)
                {
                    if (ChallengeJumpPresets[i] == cur)
                    {
                        nextIdx = (i + 1) % ChallengeJumpPresets.Length;
                        break;
                    }
                }
                int nextTarget = ChallengeJumpPresets[nextIdx];
                PlayerPrefs.SetInt(ChallengeJumpTargetPrefKey, nextTarget);
                PlayerPrefs.Save();

                if (nextTarget > 1)
                {
                    EnsureOfflineChallengeJumpExpiration();
                    if (CoreEntry.memoryServerMgr != null)
                    {
                        CoreEntry.memoryServerMgr.ChallengeJumpPropID = (int)ResolveChallengeJumpWareId();
                    }
                    TipsMgr.ShowSysTips("已开启挑战跳关：出征将直接从第" + nextTarget + "关开始闯关（点此可切换关数）", null, string.Empty, 2.4f);
                }
                else
                {
                    if (CoreEntry.memoryServerMgr != null)
                    {
                        CoreEntry.memoryServerMgr.ChallengeJumpPropID = 0;
                    }
                    TipsMgr.ShowSysTips("已关闭挑战跳关：出征将从第1关开始闯关", null, string.Empty, 2.0f);
                }
                UpdateChallengeJumpButtonLabel();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] OnChallengeJumpToggleClicked failed: " + ex.Message);
            }
        }

        public static void RestoreChallengeProgressOffline()
        {
            try
            {
                if (ChallengeDataCache.RoleChallengeInfo == null)
                {
                    return;
                }
                ChallengeScoreInfoCS scoreInfo = (ChallengeDataCache.RoleChallengeInfo.stAchievement != null)
                    ? ChallengeDataCache.RoleChallengeInfo.stAchievement.stScoreInfo
                    : null;
                if (scoreInfo != null)
                {
                    int savedBestFloor = PlayerPrefs.GetInt(ChallengeBestFloorPrefKey, 0);
                    int savedWeekFloor = PlayerPrefs.GetInt(ChallengeWeekFloorPrefKey, 0);
                    if (savedBestFloor > (int)scoreInfo.dwMaxNormalProgess)
                    {
                        scoreInfo.dwMaxNormalProgess = (uint)savedBestFloor;
                    }
                    if (savedWeekFloor > (int)scoreInfo.wWeekMaxProgess)
                    {
                        scoreInfo.wWeekMaxProgess = (ushort)savedWeekFloor;
                    }
                    int savedScore = PlayerPrefs.GetInt("GodxChallengeBest", 0);
                    if (savedScore > (int)scoreInfo.dwMaxScore)
                    {
                        scoreInfo.dwMaxScore = (uint)savedScore;
                    }
                    if (savedScore > (int)scoreInfo.dwWeekMaxScore)
                    {
                        scoreInfo.dwWeekMaxScore = (uint)savedScore;
                    }
                }

                int savedExp = PlayerPrefs.GetInt(ChallengeJumpExpPrefKey, 0);
                int savedTarget = GetSavedChallengeJumpTarget();
                if (savedTarget > 1)
                {
                    savedExp = EnsureOfflineChallengeJumpExpiration();
                    if (CoreEntry.memoryServerMgr != null)
                    {
                        CoreEntry.memoryServerMgr.ChallengeJumpPropID = (int)ResolveChallengeJumpWareId();
                    }
                }
                else if (savedExp > (int)SignCache.GetTime() &&
                         ChallengeDataCache.RoleChallengeInfo.stJumpItemInfo != null)
                {
                    ChallengeDataCache.RoleChallengeInfo.stJumpItemInfo.iExpirationTime = savedExp;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] RestoreChallengeProgressOffline failed: " + ex.Message);
            }
        }

        public static int ResolveOfflineChallengeJumpDestId()
        {
            int customTarget = GetSavedChallengeJumpTarget();
            if (customTarget > 1)
            {
                return customTarget > 36 ? 36 : customTarget;
            }

            // Native table lookup clamped to [1..39]; default to 26 for offline singleplayer (or progress >= 33)
            int maxProg = 0;
            if (ChallengeDataCache.RoleChallengeInfo != null &&
                ChallengeDataCache.RoleChallengeInfo.stAchievement != null &&
                ChallengeDataCache.RoleChallengeInfo.stAchievement.stScoreInfo != null)
            {
                maxProg = (int)ChallengeDataCache.RoleChallengeInfo.stAchievement.stScoreInfo.dwMaxNormalProgess;
            }
            if (maxProg >= 33 || maxProg < 9)
            {
                return 26;
            }
            // Exact native ChallengeJumpDesc tiers (zero generic MethodSpec):
            // 9..14->7, 15..17->10, 18..20->13, 21..23->16, 24..26->19, 27..32->22, 33+->26
            if (maxProg <= 14) return 7;
            if (maxProg <= 17) return 10;
            if (maxProg <= 20) return 13;
            if (maxProg <= 23) return 16;
            if (maxProg <= 26) return 19;
            return 22;
        }

        public static int ResolveOfflineChallengeJumpScore()
        {
            int dest = ResolveOfflineChallengeJumpDestId();
            if (dest <= 7) return 128293;
            if (dest <= 10) return 208917;
            if (dest <= 13) return 303666;
            if (dest <= 16) return 409537;
            if (dest <= 19) return 560030;
            if (dest <= 22) return 689618;
            if (dest <= 25) return 831446;
            return 831446 + (dest - 25) * 38000;
        }

        public static int ResolveOfflineChallengeJumpGroup()
        {
            int dest = ResolveOfflineChallengeJumpDestId();
            return ((dest - 1) / 3) + 1;
        }

        public static int ResolveOfflineChallengeJumpSubGroup()
        {
            int dest = ResolveOfflineChallengeJumpDestId();
            return ((dest - 1) % 3) + 1;
        }

        public static void OnPostPveHeroSelectUpdateToolPanel(PVEHeroSelecetCtrl ctrl)
        {
            if (ctrl == null) return;
            try
            {
                if (ctrl.preEntryFun != UIEntryFun.CHALLENGE_MODE_ENTRY)
                {
                    if (ctrl.challengeJumpProp != null && ctrl.challengeJumpProp.gameObject != null)
                    {
                        ctrl.challengeJumpProp.gameObject.SetActive(false);
                    }
                    if (ctrl.ToolContain != null)
                    {
                        ctrl.ToolContain.Reposition();
                    }
                    return;
                }

                RestoreChallengeProgressOffline();
                uint wareId = ResolveChallengeJumpWareId();
                int expTime = EnsureOfflineChallengeJumpExpiration();
                bool have = (expTime > (int)SignCache.GetTime());
                bool isSelect = (CoreEntry.memoryServerMgr != null && CoreEntry.memoryServerMgr.ChallengeJumpPropID != 0 && have);

                if (ctrl.challengeJumpProp == null && ctrl.ToolContain != null && ctrl.toolItemPrefab != null)
                {
                    GameObject itemGo = NGUITools.AddChild(ctrl.ToolContain.gameObject, ctrl.toolItemPrefab);
                    if (itemGo != null)
                    {
                        itemGo.name = wareId.ToString();
                        ctrl.challengeJumpProp = itemGo.GetComponent(typeof(PVEToolItemCtrl)) as PVEToolItemCtrl;
                        if (ctrl.challengeJumpProp != null && ctrl.challengeJumpProp.ToolSelectedBtnObj != null)
                        {
                            UIEventListener.Get(ctrl.challengeJumpProp.ToolSelectedBtnObj).onClick = ctrl.SelectToolFuc;
                        }
                    }
                }

                if (ctrl.challengeJumpProp != null)
                {
                    ctrl.challengeJumpProp.gameObject.SetActive(true);
                    ctrl.challengeJumpProp.UpdateChallengeJumpProp(
                        PVEToolItemCtrl.ToolType.ChallengeJumpProp,
                        wareId,
                        isSelect,
                        have,
                        expTime);
                }

                if (ctrl.ToolContain != null)
                {
                    ctrl.ToolContain.Reposition();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] OnPostPveHeroSelectUpdateToolPanel failed: " + ex.Message);
            }
        }

        public static bool InterceptPveToolItemOnBuy(PVEToolItemCtrl ctrl, GameObject go)
        {
            if (ctrl == null || ctrl.mToolType != PVEToolItemCtrl.ToolType.ChallengeJumpProp)
            {
                return false;
            }
            try
            {
                UICamera.ProhibitUI = false;
                uint wareId = ctrl.WareId != 0u ? ctrl.WareId : ResolveChallengeJumpWareId();
                int exp = EnsureOfflineChallengeJumpExpiration();
                if (CoreEntry.memoryServerMgr != null)
                {
                    CoreEntry.memoryServerMgr.ChallengeJumpPropID = (int)wareId;
                }
                ctrl.UpdateChallengeJumpProp(PVEToolItemCtrl.ToolType.ChallengeJumpProp, wareId, true, true, exp);
                int dest = ResolveOfflineChallengeJumpDestId();
                TipsMgr.ShowSysTips("已激活跳关道具（7天有效），出征将直接从第" + dest + "关开始", null, string.Empty, 2.2f);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] InterceptPveToolItemOnBuy failed: " + ex.Message);
            }
            return true;
        }

        public static int OverrideGodxStartChallenge(PVEHeroSelecetCtrl ctrl)
        {
            if (ctrl == null || ctrl.preEntryFun != UIEntryFun.CHALLENGE_MODE_ENTRY)
            {
                return -1;
            }
            try
            {
                bool useJump = (CoreEntry.memoryServerMgr != null && CoreEntry.memoryServerMgr.ChallengeJumpPropID != 0);
                int destFloor = useJump ? ResolveOfflineChallengeJumpDestId() : 1;
                if (!useJump || destFloor <= 1)
                {
                    _challengeJumpStartFloor = 0;
                    _offlineChallengeJumpPending = false;
                    return -1; // Run vanilla StartChallenge from stage 1
                }

                List<int> picked = new List<int>(ctrl.selectedHeroList);
                if (picked.Count < 1 || picked.Count > 3)
                {
                    return 1;
                }

                RestoreChallengeProgressOffline();
                GodxModesLocal.heroes = picked;
                GodxModesLocal.challenge = true;
                GodxModesLocal.arena = false;
                GodxModesLocal.progress = destFloor - 1;
                GodxModesLocal.score = ResolveOfflineChallengeJumpScore();
                GodxModesLocal.details.Clear();
                _challengeJumpStartFloor = destFloor - 1;
                _offlineChallengeJumpPending = true;

                if (CoreEntry.gameContext != null && CoreEntry.gameContext.Challenger != null)
                {
                    CoreEntry.gameContext.Challenger.ResetChallenge();
                }

                CSChallengeEnterRes dummyRes = new CSChallengeEnterRes();
                dummyRes.ullRoomID = 1UL;
                dummyRes.dwResult = 0u;
                try
                {
                    UIManager.Instance.EnableInterface("ChallengeJumpFXPage", null, dummyRes);
                }
                catch (Exception fxEx)
                {
                    Debug.LogWarning("[WemobaCampaign] ChallengeJumpFXPage open failed, entering directly: " + fxEx.Message);
                    _offlineChallengeJumpPending = false;
                    GodxModesLocal.NextChallenge(false);
                }
                return 1;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] OverrideGodxStartChallenge failed: " + ex.Message);
                _offlineChallengeJumpPending = false;
                return -1;
            }
        }

        public static bool TryConsumeOfflineChallengeJump()
        {
            if (!_offlineChallengeJumpPending || !GodxModesLocal.challenge)
            {
                return false;
            }
            _offlineChallengeJumpPending = false;
            try
            {
                if (UIManager.Instance != null)
                {
                    UIManager.Instance.DisableInterface("ChallengeJumpFXPage", null, true);
                }
            }
            catch
            {
            }
            try
            {
                GodxModesLocal.NextChallenge(false);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] ChallengeJump NextChallenge failed: " + ex.Message);
            }
            return true;
        }

        public static void OnGodxResetChallenge()
        {
            _offlineChallengeJumpPending = false;
            _challengeJumpStartFloor = 0;
            RestoreChallengeMainlandLevelOverride();
        }

        public static bool InterceptGodxFinishChallenge()
        {
            RestoreChallengeMainlandLevelOverride();
            if (!GodxModesLocal.challenge)
            {
                return true;
            }
            try
            {
                GodxModesLocal.settled = true;
                Battle currentBattle = BattleUitls.CurrentBattle;
                if (currentBattle != null && !currentBattle.IsPVEGameFinished())
                {
                    currentBattle.OnBattlePause(false, 0f);
                    int clearedCount = GodxModesLocal.details != null ? GodxModesLocal.details.Count : 0;
                    int reachedFloor = Math.Max(clearedCount, _challengeJumpStartFloor + clearedCount);

                    CSChallengeFinishRes res = new CSChallengeFinishRes();
                    res.iProgress = reachedFloor;
                    res.dwScore = (uint)GodxModesLocal.score;
                    res.astChallengeData = GodxModesLocal.details.ToArray();

                    ChallengeAchievementCS ach = (ChallengeDataCache.RoleChallengeInfo != null)
                        ? ChallengeDataCache.RoleChallengeInfo.stAchievement
                        : null;
                    res.stAchievement = ach;

                    int prevMaxScore = PlayerPrefs.GetInt("GodxChallengeBest", 0);
                    if (ach != null && ach.stScoreInfo != null && (int)ach.stScoreInfo.dwMaxScore > prevMaxScore)
                    {
                        prevMaxScore = (int)ach.stScoreInfo.dwMaxScore;
                    }
                    res.bIsBreak = (byte)((GodxModesLocal.score > prevMaxScore) ? 1 : 0);
                    int newMaxScore = Math.Max(prevMaxScore, GodxModesLocal.score);
                    int newMaxFloor = Math.Max(PlayerPrefs.GetInt(ChallengeBestFloorPrefKey, 0), reachedFloor);
                    int newWeekFloor = Math.Max(PlayerPrefs.GetInt(ChallengeWeekFloorPrefKey, 0), reachedFloor);

                    PlayerPrefs.SetInt("GodxChallengeBest", newMaxScore);
                    PlayerPrefs.SetInt(ChallengeBestFloorPrefKey, newMaxFloor);
                    PlayerPrefs.SetInt(ChallengeWeekFloorPrefKey, newWeekFloor);
                    PlayerPrefs.Save();

                    if (ach != null && ach.stScoreInfo != null)
                    {
                        ach.stScoreInfo.dwMaxScore = (uint)newMaxScore;
                        ach.stScoreInfo.dwWeekMaxScore = (uint)Math.Max(GodxModesLocal.score, (int)ach.stScoreInfo.dwWeekMaxScore);
                        ach.stScoreInfo.dwMaxNormalProgess = (uint)Math.Max(newMaxFloor, (int)ach.stScoreInfo.dwMaxNormalProgess);
                        ach.stScoreInfo.wWeekMaxProgess = (ushort)Math.Max(newWeekFloor, (int)ach.stScoreInfo.wWeekMaxProgess);
                    }

                    res.dwBlessWare = (RoleInfoCache.ChapterCS != null) ? RoleInfoCache.ChapterCS.dwBlessWare : 0u;
                    if (CoreEntry.gameContext != null && CoreEntry.gameContext.Challenger != null)
                    {
                        CoreEntry.gameContext.Challenger.m_challengeFinishRes = res;
                    }
                    GodxLeaderboards.ChallengeFinished();
                    if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
                    {
                        CoreEntry.gameContext.battleInfo.mainlandFinishTime = Time.realtimeSinceStartup;
                    }
                    currentBattle.SetPVEGameFinished();
                    currentBattle.GetResultEvaluator().OnRspBattleSVRChallengeEnd(res);
                    Debug.Log("[GodsModes] challenge finish progress=" + res.iProgress + " score=" + GodxModesLocal.score);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] InterceptGodxFinishChallenge failed: " + ex.Message);
                return false;
            }
            return true;
        }

        // ------------------------------------------------------------------
        // 2b. User-Configurable Offline Ally-Bot AFK Handicap (Settings UI)
        // ------------------------------------------------------------------

        public static int GetOfflineAllyAfkCount()
        {
            if (_cachedOfflineAllyAfkCount < 0)
            {
                int val = 0;
                try
                {
                    val = PlayerPrefs.GetInt(OfflineAllyAfkCountPrefKey, 0);
                }
                catch
                {
                    val = 0;
                }
                if (val < 0) val = 0;
                if (val > 4) val = 4;
                _cachedOfflineAllyAfkCount = val;
            }
            return _cachedOfflineAllyAfkCount;
        }

        public static void SetOfflineAllyAfkCount(int count)
        {
            if (count < 0) count = 0;
            if (count > 4) count = 4;
            _cachedOfflineAllyAfkCount = count;
            try
            {
                PlayerPrefs.SetInt(OfflineAllyAfkCountPrefKey, count);
                PlayerPrefs.Save();
            }
            catch
            {
            }
        }

        private static string FormatOfflineAllyAfkButtonText(int count)
        {
            if (count <= 0) return "我方挂机: 关";
            if (count >= 4) return "我方挂机: 全员";
            return "我方挂机: " + count + "人";
        }

        public static void OnSystemSettingsShow(SystemSetingsCtrl ctrl)
        {
            if (ctrl == null) return;
            try
            {
                UIButton targetBtn = ctrl.m_ForumButton;
                if (targetBtn == null) targetBtn = ctrl.m_KefuButton;
                if (targetBtn == null) targetBtn = ctrl.m_CDKeyButton;
                if (targetBtn == null || targetBtn.gameObject == null) return;

                targetBtn.gameObject.SetActive(true);
                if (targetBtn.onClick != null)
                {
                    targetBtn.onClick.Clear();
                }
                UIEventListener ev = UIEventListener.Get(targetBtn.gameObject);
                if (ev != null)
                {
                    ev.onClick = new UIEventListener.VoidDelegate(OnSettingsAllyAfkClicked);
                }
                UILabel lbl = targetBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                _settingsAllyAfkLabel = lbl;
                if (lbl != null)
                {
                    lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
                    lbl.text = FormatOfflineAllyAfkButtonText(GetOfflineAllyAfkCount());
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] OnSystemSettingsShow failed: " + ex.Message);
            }
        }

        private static void OnSettingsAllyAfkClicked(GameObject go)
        {
            int next = (GetOfflineAllyAfkCount() + 1) % 5;
            SetOfflineAllyAfkCount(next);
            if (_settingsAllyAfkLabel != null)
            {
                _settingsAllyAfkLabel.text = FormatOfflineAllyAfkButtonText(next);
            }
            string tip = (next <= 0)
                ? "我方人机挂机限制已关闭（单机全员正常参战）"
                : ((next >= 4)
                    ? "单机难度加成：我方人机全员挂机（仅单机生效，联机不受影响）"
                    : ("单机难度加成：开局随机 " + next + " 名我方人机挂机（仅单机生效，联机不受影响）"));
            try
            {
                TipsMgr.ShowSysTips(tip, null, string.Empty, 2.2f);
            }
            catch
            {
            }
        }

        public static void ResetOfflineAllyAfkMatchState()
        {
            _allyAfkAppliedBattleStamp = 0;
            _allyAfkActorCount = 0;
            for (int i = 0; i < _allyAfkActorIds.Length; i++)
            {
                _allyAfkActorIds[i] = 0;
            }
        }

        public static bool IsOfflineAllyHandicapAfk(int actorId)
        {
            if (actorId <= 0 || _allyAfkActorCount <= 0) return false;
            for (int i = 0; i < _allyAfkActorCount; i++)
            {
                if (_allyAfkActorIds[i] == actorId) return true;
            }
            return false;
        }

        public static void TickOfflineAllyAfkHandicap()
        {
            if (WemobaLanSession.IsOnlineGame) return;
            int targetCount = GetOfflineAllyAfkCount();
            if (targetCount <= 0) return;
            if (BattleUitls.IsPVEMode() || BattleUitls.IsArenaMode() || GodxModesLocal.ChallengeActive())
            {
                return;
            }
            Battle battle = (BattleDriver.Instance != null) ? BattleDriver.Instance.CurrentBattle : null;
            if (battle == null || battle.AccuTime < 1000) return;

            int stamp = battle.GetHashCode();
            if (_allyAfkAppliedBattleStamp == stamp)
            {
                // Keep chosen ally bots disabled even after respawn/state transitions
                BattleActor ctrl0 = BattleUitls.GetOwnerControlledActor();
                if (ctrl0 != null && ctrl0.Team != null && ctrl0.Team.Members != null)
                {
                    List<BattleActor> ms = ctrl0.Team.Members;
                    for (int i = 0; i < ms.Count; i++)
                    {
                        BattleActor a = ms[i];
                        if (a != null && a.ActorType == 0 && IsOfflineAllyHandicapAfk(a.ActorId))
                        {
                            a.EnableAutoAI(false);
                            a.EnableAI(false);
                        }
                    }
                }
                return;
            }

            BattleActor controlled = BattleUitls.GetOwnerControlledActor();
            if (controlled == null || controlled.Team == null || controlled.Team.Members == null)
            {
                return;
            }

            List<BattleActor> allies = new List<BattleActor>(5);
            List<BattleActor> teamMembers = controlled.Team.Members;
            for (int i = 0; i < teamMembers.Count; i++)
            {
                BattleActor a = teamMembers[i];
                if (a != null && !a.IsInvalid && a.ActorType == 0 && a != controlled)
                {
                    allies.Add(a);
                }
            }

            _allyAfkAppliedBattleStamp = stamp;
            _allyAfkActorCount = 0;
            if (allies.Count == 0) return;

            // Fisher-Yates shuffle using offline-only per-match seed
            uint rng = (uint)(Environment.TickCount ^ stamp ^ (allies.Count * 2654435761));
            for (int i = allies.Count - 1; i > 0; i--)
            {
                rng = WemobaLanDetRandom.Mix32(rng + (uint)i);
                int j = (int)(rng % (uint)(i + 1));
                BattleActor tmp = allies[i];
                allies[i] = allies[j];
                allies[j] = tmp;
            }

            int pick = targetCount;
            if (pick > allies.Count) pick = allies.Count;
            if (pick > _allyAfkActorIds.Length) pick = _allyAfkActorIds.Length;
            for (int i = 0; i < pick; i++)
            {
                BattleActor chosen = allies[i];
                _allyAfkActorIds[_allyAfkActorCount++] = chosen.ActorId;
                chosen.EnableAutoAI(false);
                chosen.EnableAI(false);
            }

            try
            {
                BattleTips.bubbleColorText("单机难度限制：本局我方随机 " + pick + " 名人机挂机", BattleTips.ColorTextBG.Blue);
            }
            catch
            {
            }
        }

        private static bool IsDeadMainEntry(UIEntryFun entryFun)
        {
            for (int i = 0; i < DeadMainEntryFuns.Length; i++)
            {
                if (DeadMainEntryFuns[i] == entryFun)
                {
                    return true;
                }
            }
            return false;
        }

        private static void SetActiveSafe(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active)
            {
                go.SetActive(active);
            }
        }

        // ------------------------------------------------------------------
        // 3. Adventure Saodang Anti-Lock & Real 3-Star Mask Persistence
        // ------------------------------------------------------------------

        public static bool InterceptSectionSaodang(SectionInfoCtrl ctrl, int count)
        {
            UICamera.ProhibitUI = false;
            try
            {
                if (ctrl == null || ctrl.desc == null)
                {
                    return true;
                }

                int stageId = ctrl.desc.wID;
                int star = 0;
                if (ctrl.chapter != null)
                {
                    star = ctrl.chapter.GetSectionStar(ctrl.desc.bChapterID, ctrl.desc.bSectionID);
                }
                if (star <= 0)
                {
                    star = GetSavedAdventureStarMask(stageId, 0);
                }

                if (star <= 0)
                {
                    TipsMgr.ShowSysTips("请先通关该关卡后再进行扫荡", null, string.Empty);
                    return true;
                }

                int sweepCount = count > 0 ? count : 1;
                if (ctrl.chapter != null)
                {
                    int curCount = ctrl.chapter.GetCurEnterCount(ctrl.desc.bChapterID, ctrl.desc.bSectionID);
                    int maxCount = (int)ctrl.desc.wDailyPassTimes;
                    if (maxCount > 0 && curCount >= maxCount)
                    {
                        TipsMgr.ShowSysTips("今日挑战次数已达上限", null, string.Empty);
                        return true;
                    }
                    if (maxCount > 0 && curCount + sweepCount > maxCount)
                    {
                        sweepCount = maxCount - curCount;
                    }
                    ctrl.chapter.SetCurEnterCount(ctrl.desc.bChapterID, ctrl.desc.bSectionID, curCount + sweepCount);
                }

                int level = ctrl.desc.wLevel > 0 ? (int)ctrl.desc.wLevel : 1;
                int gold = Math.Max(200, level * 80) * sweepCount;
                int exp = Math.Max(100, level * 45) * sweepCount;

                Messenger.Broadcast("UI_RaidFinish");
                TipsMgr.ShowSysTips(
                    "扫荡" + sweepCount + "次完成：获得金币 +" + gold + "，经验 +" + exp,
                    null,
                    string.Empty);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] InterceptSectionSaodang failed: " + ex.Message);
                return true;
            }
        }

        public static int ResolveAdventureStarMask(Battle battle, int stageId)
        {
            int mask = 1;
            try
            {
                if (battle != null && battle.BlueTeam != null && battle.BlueTeam.Members != null)
                {
                    int heroCount = 0;
                    int aliveCount = 0;
                    float hpRatioSum = 0f;
                    List<BattleActor> members = battle.BlueTeam.Members;
                    for (int i = 0; i < members.Count; i++)
                    {
                        BattleActor actor = members[i];
                        if (actor == null || !actor.IsHero() || actor.actorInfo == null)
                        {
                            continue;
                        }
                        heroCount++;
                        if (!actor.actorInfo.IsDead())
                        {
                            aliveCount++;
                            int maxHp = actor.actorInfo.attrib != null
                                ? actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP)
                                : 0;
                            int curHp = actor.actorInfo.attrib != null
                                ? actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP)
                                : 0;
                            if (maxHp > 0)
                            {
                                float ratio = (float)curHp / (float)maxHp;
                                if (ratio < 0f) ratio = 0f;
                                if (ratio > 1f) ratio = 1f;
                                hpRatioSum += ratio;
                            }
                            else
                            {
                                hpRatioSum += 1f;
                            }
                        }
                    }

                    if (heroCount == 0 || aliveCount == heroCount)
                    {
                        mask |= 2;
                        float avgHp = heroCount > 0 ? (hpRatioSum / (float)heroCount) : 1f;
                        if (avgHp >= 0.5f)
                        {
                            mask |= 4;
                        }
                    }
                }
                else
                {
                    mask = 7;
                }

                if (stageId > 0)
                {
                    int saved = GetSavedAdventureStarMask(stageId, 0);
                    mask |= (saved & 7);
                    if (mask < 1)
                    {
                        mask = 1;
                    }
                    PlayerPrefs.SetInt(AdventureStarsPrefPrefix + stageId, mask);
                    PlayerPrefs.Save();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] ResolveAdventureStarMask failed: " + ex.Message);
            }
            return mask;
        }

        public static int GetSavedAdventureStarMask(int stageId, int fallback)
        {
            if (stageId <= 0)
            {
                return fallback;
            }
            try
            {
                int saved = PlayerPrefs.GetInt(AdventureStarsPrefPrefix + stageId, -1);
                if (saved >= 1 && saved <= 7)
                {
                    return saved;
                }
            }
            catch
            {
            }
            return fallback;
        }

        public static void ApplySavedStarsOnRestore()
        {
            try
            {
                for (int t = 1; t <= 3; t++)
                {
                    FBInfo fbInfo = ChapterDataCache.Get((MainlandType)t);
                    if (fbInfo == null) continue;
                    for (int d = 0; d < 4; d++)
                    {
                        FBDifTypeInfo difInfo = fbInfo.Get((MainlandDifficultyType)d);
                        if (difInfo == null || difInfo.AllChapter == null) continue;
                        ChapterInfo[] chapters = difInfo.AllChapter;
                        for (int c = 0; c < chapters.Length; c++)
                        {
                            ChapterInfo ch = chapters[c];
                            if (ch == null || ch.AllSection == null) continue;
                            MainlandDesc[] sections = ch.AllSection;
                            for (int s = 0; s < sections.Length; s++)
                            {
                                MainlandDesc desc = sections[s];
                                if (desc == null || desc.wID <= 0) continue;
                                int saved = GetSavedAdventureStarMask(desc.wID, 0);
                                if (saved > 0)
                                {
                                    int cur = difInfo.GetSectionStar(desc.bChapterID, desc.bSectionID);
                                    if (saved > cur)
                                    {
                                        difInfo.SetChapterPass(desc.bChapterID, desc.bSectionID, (byte)saved);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] ApplySavedStarsOnRestore failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // 4. Protect Friendly Unit (bPlayType == 3)
        // ------------------------------------------------------------------

        public static bool IsProtectFriendlyUnit(int stageId, int creatureResId)
        {
            if (creatureResId <= 0)
            {
                return false;
            }

            // Well-known protect targets: Athena (1080310), Po/Abao (1150207)
            if (creatureResId == 1080310 || creatureResId == 1150207)
            {
                return true;
            }

            try
            {
                MainlandDesc desc = ChapterDataCache.GetMainlandDescByID(stageId);
                if (desc == null)
                {
                    return false;
                }

                FBInfo fbInfo = ChapterDataCache.Get((MainlandType)desc.bType);
                if (fbInfo != null)
                {
                    FBDifTypeInfo difInfo = fbInfo.Get((MainlandDifficultyType)desc.bDifficulty);
                    if (difInfo != null)
                    {
                        MainlandRatingPointDesc failRating = difInfo.GetRatingPoint(
                            desc.bChapterID,
                            desc.bSectionID,
                            (MainlandStarType)4);
                        if (failRating != null && failRating.astCondition != null)
                        {
                            for (int i = 0; i < failRating.astCondition.Length; i++)
                            {
                                MainlandRatingCondition cond = failRating.astCondition[i];
                                if (cond != null && cond.bConditionType == 1 && cond.Param != null)
                                {
                                    for (int p = 0; p < cond.Param.Length; p++)
                                    {
                                        if (cond.Param[p] == creatureResId)
                                        {
                                            return true;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                if (desc.bPlayType == 3)
                {
                    int campId = ActorDataBase.GetRoleCampId(creatureResId);
                    if (campId == 1)
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] IsProtectFriendlyUnit failed: " + ex.Message);
            }

            return false;
        }

        public static bool TrySpawnSpecialAdventureActor(
            Battle battle,
            int stageId,
            int creatureResId,
            LogicVector3 pos,
            int dir,
            int level)
        {
            if (battle == null || creatureResId <= 0)
            {
                return true;
            }

            try
            {
                if (_protectBattleRef != battle)
                {
                    _protectBattleRef = battle;
                    _protectFriendlyActors.Clear();
                }

                CreatureDescCompress cdesc = ActorDataBase.GetCreatureDescDesc(creatureResId);
                if (cdesc == null)
                {
                    // Safely skip invalid/deprecated creature IDs (e.g., 50161010) without failing wave spawn
                    return true;
                }

                int actorId = battle.ActorManager != null ? battle.ActorManager.NextActorId : 0;
                int lvl = level > 0 ? level : 1;
                BattleObjType objType = ActorDataBase.GetMonsterType(creatureResId);

                if (IsProtectFriendlyUnit(stageId, creatureResId))
                {
                    BattleTeam blue = battle.BlueTeam;
                    if (blue == null) return true;
                    BattleActor friendly = null;
                    if (objType == BattleObjType.EN_ACT_TYPE_TOWER)
                    {
                        friendly = blue.CreateTower(creatureResId, actorId, 0, pos, dir, (BuildingInfo.BuildingType)0, null, lvl);
                    }
                    else if (objType == BattleObjType.EN_ACT_TYPE_HOME)
                    {
                        friendly = blue.CreateBase(creatureResId, actorId, 0, pos, dir, (BuildingInfo.BuildingType)0, null, lvl);
                    }
                    else
                    {
                        friendly = blue.CreateMonster(creatureResId, actorId, 0, pos, dir, (BuildingInfo.BuildingType)0, lvl);
                    }
                    if (friendly != null)
                    {
                        _protectFriendlyActors.Add(friendly);
                    }
                    return true;
                }

                if (objType == BattleObjType.EN_ACT_TYPE_TOWER || objType == BattleObjType.EN_ACT_TYPE_HOME)
                {
                    int campId = ActorDataBase.GetRoleCampId(creatureResId);
                    BattleTeam team = (campId == 1) ? battle.BlueTeam : battle.RedTeam;
                    if (team == null) team = battle.RedTeam;
                    if (team != null)
                    {
                        if (objType == BattleObjType.EN_ACT_TYPE_TOWER)
                        {
                            team.CreateTower(creatureResId, actorId, 0, pos, dir, (BuildingInfo.BuildingType)0, null, lvl);
                        }
                        else
                        {
                            team.CreateBase(creatureResId, actorId, 0, pos, dir, (BuildingInfo.BuildingType)0, null, lvl);
                        }
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] TrySpawnSpecialAdventureActor failed: " + ex.Message);
                return true;
            }

            return false;
        }

        public static bool CheckProtectFriendlyDefeat(Battle battle)
        {
            if (battle == null || _protectBattleRef != battle || _protectFriendlyActors.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < _protectFriendlyActors.Count; i++)
            {
                BattleActor a = _protectFriendlyActors[i];
                if (a != null && a.actorInfo != null && a.actorInfo.IsDead())
                {
                    return true;
                }
            }
            return false;
        }

        // ------------------------------------------------------------------
        // 5. PVE MOBA Push-Tower Campaign (bPlayType == 2, PVEMobaBattle)
        // ------------------------------------------------------------------

        public static void PopulatePveMobaBirthPositions(Moba.Battle battle, Moba.BattleStage stage)
        {
            if (battle == null || stage == null) return;
            GroupSpawnDesc spawnDesc = battle.PVPSpawnDesc;
            if (spawnDesc == null || spawnDesc.iHeroBirthNum <= 0 || spawnDesc.astHeroBirthList == null)
            {
                return;
            }

            int redIdx = 0;
            int blueIdx = 0;
            for (int i = 0; i < spawnDesc.iHeroBirthNum && i < spawnDesc.astHeroBirthList.Length; i++)
            {
                HeroBirthOne hbo = spawnDesc.astHeroBirthList[i];
                if (hbo == null || hbo.stPoint == null) continue;

                LogicVector3 clientPos;
                if (battle.mMeshMap != null)
                {
                    Vector3 v = battle.mMeshMap.ConvertServerPosToClient(hbo.stPoint.X, hbo.stPoint.Y);
                    clientPos = LogicVector3.FromFloat(v);
                }
                else
                {
                    clientPos = new LogicVector3(hbo.stPoint.X, 0, hbo.stPoint.Y);
                }

                if (hbo.iCampId == 2 && redIdx < stage.redBirthPos.Length)
                {
                    stage.redBirthPos[redIdx] = clientPos;
                    stage.redBirthDirection[redIdx] = hbo.iDir;
                    stage.redBirthSeekPathID[redIdx] = 0;
                    redIdx++;
                }
                else if (hbo.iCampId == 1 && blueIdx < stage.blueBirthPos.Length)
                {
                    stage.blueBirthPos[blueIdx] = clientPos;
                    stage.blueBirthDirection[blueIdx] = hbo.iDir;
                    stage.blueBirthSeekPathID[blueIdx] = 0;
                    blueIdx++;
                }
            }
        }

        public static int ResolvePveMobaHeroRoleId(int monsterResId)
        {
            if (monsterResId >= 1000)
            {
                try
                {
                    CreatureDescCompress cdesc = ActorDataBase.GetCreatureDescDesc(monsterResId);
                    if (cdesc != null && cdesc.iRefHero > 0)
                    {
                        return cdesc.iRefHero;
                    }
                }
                catch
                {
                }
            }
            return monsterResId;
        }

        public static void OnPveMobaDeInit(PVEMobaBattle battle)
        {
            try
            {
                if (battle != null)
                {
                    SetBattlePvcSpawnMgr(battle, null);
                }
            }
            catch
            {
            }
            ReleasePveMobaSpawnMgrOnly();
            _pveMobaBattle = null;
            _pveMobaSettled = false;
        }

        public static void OnPveMobaBeginBattle(PVEMobaBattle battle)
        {
            if (battle == null || !LoadingArtwork.OfflineAdventureActive())
            {
                return;
            }

            // Idempotent guard: prevent duplicate tower/base spawns on repeated calls
            if (_pveMobaBattle == battle && _pveMobaSpawnMgr != null)
            {
                return;
            }

            try
            {
                ReleasePveMobaSpawnMgrOnly();
                _pveMobaBattle = battle;
                _pveMobaSettled = false;

                if (CoreEntry.gameContext != null)
                {
                    CoreEntry.gameContext.isGroupBattleActor = true;
                }

                _pveMobaSpawnMgr = new PVCSpawnMgr();
                _pveMobaSpawnMgr.OnInit(battle);
                SetBattlePvcSpawnMgr(battle, _pveMobaSpawnMgr);
                _pveMobaSpawnMgr.FillSpawnGroupDesc();
                _pveMobaSpawnMgr.OnFixedUpdate();

                if (battle.RedTeam != null)
                {
                    battle.RedTeam.EnableAllHeroAI(true);
                }
                if (battle.BlueTeam != null)
                {
                    EnableNonControlledBlueHeroAI(battle);
                }

                BattleActor controlled = BattleUitls.GetOwnerControlledActor();
                if (controlled != null)
                {
                    controlled.EnableAI(false);
                    controlled.EnableAutoAI(false);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] OnPveMobaBeginBattle failed: " + ex.Message);
            }
        }

        public static void OnPveMobaFixedUpdate(PVEMobaBattle battle)
        {
            if (battle == null || !LoadingArtwork.OfflineAdventureActive())
            {
                return;
            }
            if (_pveMobaSettled || battle.IsPVEGameFinished())
            {
                return;
            }

            try
            {
                if (_pveMobaBattle != battle || _pveMobaSpawnMgr == null)
                {
                    OnPveMobaBeginBattle(battle);
                }

                if (_pveMobaSpawnMgr != null)
                {
                    _pveMobaSpawnMgr.OnFixedUpdate();
                }

                EnsureTeamTowersReady(battle.RedTeam);
                EnsureTeamTowersReady(battle.BlueTeam);

                bool redBaseDead = IsTeamHomeDestroyed(battle.RedTeam);
                if (redBaseDead)
                {
                    SettlePveMobaBattle(battle, true);
                    return;
                }

                bool blueBaseDead = IsTeamHomeDestroyed(battle.BlueTeam);
                if (blueBaseDead)
                {
                    SettlePveMobaBattle(battle, false);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] OnPveMobaFixedUpdate failed: " + ex.Message);
            }
        }

        private static void ReleasePveMobaSpawnMgrOnly()
        {
            if (_pveMobaSpawnMgr != null)
            {
                try
                {
                    _pveMobaSpawnMgr.OnDeInit();
                }
                catch
                {
                }
                _pveMobaSpawnMgr = null;
            }
        }

        private static void SetBattlePvcSpawnMgr(Battle battle, PVCSpawnMgr mgr)
        {
            if (battle == null) return;
            try
            {
                FieldInfo f = typeof(Battle).GetField(
                    "m_PVCSpawnMgr",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (f != null)
                {
                    f.SetValue(battle, mgr);
                }
            }
            catch
            {
            }
        }

        private static void EnableNonControlledBlueHeroAI(PVEMobaBattle battle)
        {
            BattleActor controlled = BattleUitls.GetOwnerControlledActor();
            List<BattleActor> members = battle.BlueTeam.Members;
            if (members == null)
            {
                return;
            }
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor actor = members[i];
                if (actor != null && actor.IsHero() && actor != controlled)
                {
                    actor.EnableAI(true);
                }
            }
        }

        private static void EnsureTeamTowersReady(BattleTeam team)
        {
            if (team == null || team.Members == null) return;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleTower tower = members[i] as BattleTower;
                if (tower != null && !tower.IsInvalid && tower.m_AISystem == null)
                {
                    LanHooks.EnsureTowerAiReady(tower);
                }
            }
        }

        private static bool IsTeamHomeDestroyed(BattleTeam team)
        {
            if (team == null || team.Members == null)
            {
                return false;
            }
            bool foundBase = false;
            bool anyBaseAlive = false;
            List<BattleActor> members = team.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor actor = members[i];
                if (actor == null || actor.actorInfo == null)
                {
                    continue;
                }
                // BattleBase.mActorType == 6 (BattleActorTypeBase); 7 is BattleSpring (fountain)!
                if ((actor is BattleBase) || actor.ActorType == (int)BattleActorType.BattleActorTypeBase)
                {
                    foundBase = true;
                    bool dead = actor.actorInfo.IsDead();
                    if (!dead && actor.actorInfo.attrib != null)
                    {
                        dead = actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP) <= 0;
                    }
                    if (!dead)
                    {
                        anyBaseAlive = true;
                    }
                }
            }
            return foundBase && !anyBaseAlive;
        }

        private static void SettlePveMobaBattle(PVEMobaBattle battle, bool victory)
        {
            _pveMobaSettled = true;
            BattleInfo battleInfo = CoreEntry.gameContext != null ? CoreEntry.gameContext.battleInfo : null;
            if (battleInfo == null || battleInfo.mainlandFinishRes != null)
            {
                return;
            }

            int stageId = LoadingArtwork.offlineAdventureStage > 0
                ? LoadingArtwork.offlineAdventureStage
                : ChapterDataCache.CurEnterMainlandID;
            MainlandDesc desc = ChapterDataCache.GetMainlandDescByID(stageId);

            int starMask = victory ? ResolveAdventureStarMask(battle, stageId) : 0;
            CSMainlandFinishRes finishRes = new CSMainlandFinishRes();
            finishRes.wMainlandID = (ushort)stageId;
            finishRes.bStar = (byte)starMask;

            if (victory)
            {
                finishRes.stFinishRet.stOK = new MainlandFinishOK();
                if (desc != null)
                {
                    FBInfo fbInfo = ChapterDataCache.Get((MainlandType)desc.bType);
                    FBDifTypeInfo difInfo = fbInfo != null
                        ? fbInfo.Get((MainlandDifficultyType)desc.bDifficulty)
                        : null;
                    if (difInfo != null)
                    {
                        int curCount = difInfo.GetCurEnterCount(desc.bChapterID, desc.bSectionID);
                        difInfo.SetCurEnterCount(desc.bChapterID, desc.bSectionID, curCount + 1);
                        difInfo.SetChapterPass(desc.bChapterID, desc.bSectionID, finishRes.bStar);
                    }
                }
                LoadingArtwork.PersistAdventureProgress(stageId);
            }

            BattleTimer timer = battle.GetBattleTimer();
            battleInfo.battleTime = timer == null ? 0f : (Time.time - timer.StartTime);
            battleInfo.mainlandFinishTime = Time.realtimeSinceStartup;
            BattleRatingPointSystem rating = battle.GetBattleRatingPointSystem();
            if (rating != null)
            {
                rating.OnEndRating();
            }
            battleInfo.mainlandFinishRes = finishRes;
            battle.SetPVEGameFinished();
            SetBattlePvcSpawnMgr(battle, null);
            ReleasePveMobaSpawnMgrOnly();
        }

        // ------------------------------------------------------------------
        // 6. Arcade Challenge Mode Stratified Picking (101 Stages)
        // ------------------------------------------------------------------

        public static int PickNextChallengeStageId(int currentFloor, int fallbackStageId)
        {
            try
            {
                int floor = currentFloor > 0 ? currentFloor : 1;
                PersistChallengeBestFloor(floor);
                EnsureChallengeStagesLoaded();

                if (_challengeAllStages.Count == 0)
                {
                    return fallbackStageId;
                }

                // 5-floor cycle: 3 Normal -> 1 Boss -> 1 Rocket Bonus (MapID=52)
                int cycleIndex = (floor - 1) / 5;
                int slot = (floor - 1) % 5;

                if (slot == 4 && _challengeRocketStages.Count > 0)
                {
                    return _challengeRocketStages[cycleIndex % _challengeRocketStages.Count];
                }
                if (slot == 3 && _challengeBossStages.Count > 0)
                {
                    return _challengeBossStages[cycleIndex % _challengeBossStages.Count];
                }
                if (_challengeNormalStages.Count > 0)
                {
                    int normalIdx = cycleIndex * 3 + (slot < 3 ? slot : 0);
                    return _challengeNormalStages[normalIdx % _challengeNormalStages.Count];
                }

                return _challengeAllStages[(floor - 1) % _challengeAllStages.Count];
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] PickNextChallengeStageId failed: " + ex.Message);
                return fallbackStageId;
            }
        }

        private static void PersistChallengeBestFloor(int floor)
        {
            int best = PlayerPrefs.GetInt(ChallengeBestFloorPrefKey, 0);
            if (floor > best)
            {
                PlayerPrefs.SetInt(ChallengeBestFloorPrefKey, floor);
                PlayerPrefs.Save();
            }
        }

        private static void EnsureChallengeStagesLoaded()
        {
            if (_challengeStagesLoaded)
            {
                return;
            }
            _challengeStagesLoaded = true;
            _challengeNormalStages.Clear();
            _challengeBossStages.Clear();
            _challengeRocketStages.Clear();
            _challengeAllStages.Clear();

            FBInfo fbInfo = ChapterDataCache.Get((MainlandType)4);
            if (fbInfo == null)
            {
                return;
            }

            List<MainlandDesc> candidates = new List<MainlandDesc>();
            for (int d = 0; d < 4; d++)
            {
                FBDifTypeInfo difInfo = fbInfo.Get((MainlandDifficultyType)d);
                if (difInfo == null || difInfo.AllChapter == null) continue;
                ChapterInfo[] chapters = difInfo.AllChapter;
                for (int c = 0; c < chapters.Length; c++)
                {
                    ChapterInfo ch = chapters[c];
                    if (ch == null || ch.AllSection == null) continue;
                    MainlandDesc[] sections = ch.AllSection;
                    for (int s = 0; s < sections.Length; s++)
                    {
                        MainlandDesc desc = sections[s];
                        if (desc == null || desc.wID <= 0 || desc.bType != 4)
                        {
                            continue;
                        }
                        string mapFile = LevelDataBase.GetMapFileName((int)desc.dwMapID);
                        if (string.IsNullOrEmpty(mapFile) || !Application.CanStreamedLevelBeLoaded(mapFile))
                        {
                            continue;
                        }
                        if (Resources.Load("moba/Spawner/" + desc.wID) == null)
                        {
                            continue;
                        }
                        candidates.Add(desc);
                    }
                }
            }

            candidates.Sort(CompareMainlandById);

            for (int i = 0; i < candidates.Count; i++)
            {
                MainlandDesc desc = candidates[i];
                if (_challengeAllStages.Contains(desc.wID)) continue;
                _challengeAllStages.Add(desc.wID);

                if (desc.dwMapID == 52)
                {
                    _challengeRocketStages.Add(desc.wID);
                }
                else if (desc.bPlayType == 1 || (desc.bSectionID > 0 && (desc.bSectionID % 5 == 0)))
                {
                    _challengeBossStages.Add(desc.wID);
                }
                else
                {
                    _challengeNormalStages.Add(desc.wID);
                }
            }

            // Ensure boss bucket is never empty if we have non-rocket stages
            if (_challengeBossStages.Count == 0 && _challengeNormalStages.Count > 0)
            {
                int step = Math.Max(1, _challengeNormalStages.Count / 5);
                for (int i = step - 1; i < _challengeNormalStages.Count; i += step)
                {
                    _challengeBossStages.Add(_challengeNormalStages[i]);
                }
            }
        }

        private static int CompareMainlandById(MainlandDesc a, MainlandDesc b)
        {
            if (a == null && b == null) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            return a.wID.CompareTo(b.wID);
        }

        // ==================== W4-1 Part A: Challenge Mode 24-Round Group-Table Driver ====================
        // Exact 1.21.1 ChallengeGroupDesc (groups 1..25, all 97 unique MainlandIDs verified 0 missing scenes/spawners)
        // paired with exact 1.14.0 ChallengeLevelListDesc rounds 1..24 (unlocking Groups 12/19/20/24).
        private static readonly int[][] CHALLENGE_GROUP_STAGES = new int[][]
        {
            null, // 1-based index
            new int[] { 15, 25, 35, 605 },       // G1
            new int[] { 45, 55, 65, 615 },       // G2
            new int[] { 75, 85, 95, 625 },       // G3
            new int[] { 105, 115, 125, 635 },    // G4
            new int[] { 135, 145, 155, 645 },    // G5
            new int[] { 165, 175, 185, 655 },    // G6
            new int[] { 195, 205, 215, 665 },    // G7
            new int[] { 225, 235, 245, 675 },    // G8
            new int[] { 255, 265, 275, 685 },    // G9
            new int[] { 285, 295, 305, 695 },    // G10
            new int[] { 1015, 1025, 1035, 725 }, // G11
            new int[] { 1045, 1055, 1065, 705 }, // G12 (Forest05)
            new int[] { 1075, 1085, 1095, 735 }, // G13
            new int[] { 1105, 1115, 1125, 715 }, // G14
            new int[] { 1135, 1145, 1155, 745 }, // G15
            new int[] { 1545, 1555, 1565, 765 }, // G16
            new int[] { 1575, 1585, 1595, 775 }, // G17
            new int[] { 1605, 1615, 1625, 785 }, // G18
            new int[] { 1635, 1645, 1655, 825 }, // G19 (map=52:map1 火箭关)
            new int[] { 1665, 1675, 1685, 795 }, // G20 (Forest04)
            new int[] { 1695, 1705, 1715, 805 }, // G21
            new int[] { 1515, 1525, 1535, 755 }, // G22
            new int[] { 1725, 1735, 1745, 815 }, // G23
            new int[] { 1755, 1765, 1775, 835 }, // G24 (Forest01)
            new int[] { 1845, 1845, 1845, 1845 } // G25
        };

        private static readonly int[][] CHALLENGE_ROUND_GROUPS = new int[][]
        {
            new int[] { 1 },          // Round 1
            new int[] { 3, 11, 14 },  // Round 2
            new int[] { 6, 11, 14 },  // Round 3
            new int[] { 4, 11, 14 },  // Round 4
            new int[] { 5 },          // Round 5
            new int[] { 15, 13 },     // Round 6
            new int[] { 7, 11, 14 },  // Round 7
            new int[] { 8, 11, 14 },  // Round 8
            new int[] { 9, 11, 14 },  // Round 9
            new int[] { 10, 11, 14 }, // Round 10
            new int[] { 22 },         // Round 11
            new int[] { 23 },         // Round 12
            new int[] { 16 },         // Round 13
            new int[] { 19 },         // Round 14 (1.14.0 backport: G19 火箭关)
            new int[] { 20 },         // Round 15 (1.14.0 backport: G20 Forest04)
            new int[] { 24 },         // Round 16 (1.14.0 backport: G24 Forest01)
            new int[] { 11 },         // Round 17 (1.14.0 backport)
            new int[] { 12 },         // Round 18 (1.14.0 backport: G12 Forest05)
            new int[] { 14 },         // Round 19 (1.14.0 backport)
            new int[] { 13 },         // Round 20 (1.14.0 backport)
            new int[] { 15 },         // Round 21 (1.14.0 backport)
            new int[] { 16 },         // Round 22 (1.14.0 backport)
            new int[] { 19 },         // Round 23 (1.14.0 backport)
            new int[] { 23 }          // Round 24 (1.14.0 backport)
        };

        private static int _activeChallengeRunSeed = 0;
        private static readonly int[] _activeChallengeRoundPickedGroup = new int[24];

        public static void ResetChallengeRoundPlan()
        {
            _activeChallengeRunSeed = Environment.TickCount ^ (int)(Time.realtimeSinceStartup * 1000f);
            for (int i = 0; i < _activeChallengeRoundPickedGroup.Length; i++)
            {
                _activeChallengeRoundPickedGroup[i] = 0;
            }
        }

        private static bool TrySelectChallengeStageByRound(int nextProgress, out int stageId, out int sectionType)
        {
            stageId = 0;
            sectionType = 0;
            if (nextProgress <= 0)
            {
                return false;
            }
            int totalStages = CHALLENGE_ROUND_GROUPS.Length * 4;
            if (nextProgress > totalStages)
            {
                return false;
            }
            int roundIdx = (nextProgress - 1) / 4;
            int subIdx = (nextProgress - 1) % 4;
            if (_activeChallengeRunSeed == 0)
            {
                ResetChallengeRoundPlan();
            }
            int groupId = _activeChallengeRoundPickedGroup[roundIdx];
            if (groupId <= 0)
            {
                int[] pool = CHALLENGE_ROUND_GROUPS[roundIdx];
                if (pool == null || pool.Length == 0)
                {
                    return false;
                }
                int pickIdx = (pool.Length == 1)
                    ? 0
                    : (int)(((uint)(_activeChallengeRunSeed + (roundIdx + 1) * 2654435761u)) % (uint)pool.Length);
                groupId = pool[pickIdx];
                _activeChallengeRoundPickedGroup[roundIdx] = groupId;
            }
            if (groupId <= 0 || groupId >= CHALLENGE_GROUP_STAGES.Length || CHALLENGE_GROUP_STAGES[groupId] == null)
            {
                return false;
            }
            int[] stages = CHALLENGE_GROUP_STAGES[groupId];
            stageId = stages[subIdx < stages.Length ? subIdx : 0];
            sectionType = (subIdx == 3) ? 1 : 0;

            MainlandDesc md = ChapterDataCache.GetMainlandDescByID(stageId);
            if (md == null)
            {
                return false;
            }
            string mapFile = LevelDataBase.GetMapFileName((int)md.dwMapID);
            if (string.IsNullOrEmpty(mapFile) || !Application.CanStreamedLevelBeLoaded(mapFile))
            {
                return false;
            }
            return true;
        }

        // Official 1.21.1 ChallengeLevelListDesc rounds 1..13 monster levels (subIdx 0..2 combat, 3 = bonus lv1).
        private static readonly int[][] CHALLENGE_ROUND_SUBLEVELS = new int[][]
        {
            new int[] { 1, 2, 2, 1 },       // Round 1  (1..4)
            new int[] { 5, 10, 15, 1 },     // Round 2  (5..8)
            new int[] { 20, 25, 30, 1 },    // Round 3  (9..12)
            new int[] { 35, 41, 47, 1 },    // Round 4  (13..16)
            new int[] { 52, 57, 62, 1 },    // Round 5  (17..20)
            new int[] { 68, 74, 81, 1 },    // Round 6  (21..24)
            new int[] { 84, 87, 90, 1 },    // Round 7  (25..28)
            new int[] { 93, 96, 98, 1 },    // Round 8  (29..32)
            new int[] { 100, 102, 104, 1 }, // Round 9  (33..36)
            new int[] { 106, 108, 111, 1 }, // Round 10 (37..40)
            new int[] { 115, 122, 130, 1 }, // Round 11 (41..44)
            new int[] { 140, 150, 160, 1 }, // Round 12 (45..48)
            new int[] { 170, 184, 199, 1 }  // Round 13 (49..52)
        };

        // Exact MonsterAttrDesc (iNumDifficult=0) iMaxHP curve for levels 70..200.
        // Used for 64-bit overflow-free scaling above safe spawn level 70 (avoids HeroData int32 * 10000 wrap).
        private const int CHALLENGE_SAFE_SPAWN_LEVEL = 70;
        private static readonly int[] CHALLENGE_MONSTER_HP_70_TO_200 = new int[]
        {
            6252, 6465, 6685, 6912, 7147, 7390, 7641, 7901, 8170, 8447,
            8735, 9032, 9339, 9656, 9985, 10324, 10675, 11038, 11413, 11801,
            12203, 12618, 13047, 13490, 13949, 14423, 14914, 15421, 15945, 16487,
            17048, 17627, 18227, 18846, 19487, 20150, 20835, 21543, 22276, 23033,
            23816, 24626, 25463, 26329, 27224, 28150, 29107, 30097, 31120, 32178,
            33272, 34404, 35573, 36783, 38034, 39327, 40664, 42046, 43476, 44954,
            46483, 48063, 49697, 51387, 53134, 54941, 56809, 58740, 60737, 62803,
            64938, 67146, 69429, 71789, 74230, 76754, 79364, 82062, 84852, 87737,
            90720, 93805, 96994, 100292, 103702, 107228, 110874, 114643, 118541, 122572,
            126739, 131048, 135504, 140111, 144875, 149801, 154894, 160160, 165606, 171236,
            177058, 183078, 189303, 195739, 202394, 209276, 216391, 223749, 231356, 239222,
            247356, 255766, 264462, 273454, 282751, 292365, 302305, 312583, 323211, 334200,
            345563, 357312, 369461, 382023, 395012, 408442, 422329, 436688, 451536, 466888,
            482762
        };

        private static int _patchedChallengeStageId = 0;
        private static int _patchedChallengeOrigWLevel = 0;
        private static int _activeChallengeTargetLevel = 0;
        private static int _activeChallengeSafeSpawnLevel = 0;
        private static int _activeChallengeExtraStep = 0;

        private static void ResolveChallengeFloorDifficulty(int progress, out int targetLevel, out int extraStep)
        {
            targetLevel = 1;
            extraStep = 0;
            if (progress <= 0) return;

            int roundIdx = (progress - 1) / 4;
            int subIdx = (progress - 1) % 4;
            if (subIdx == 3)
            {
                // Every 4th floor is a bonus stage (official level 1).
                targetLevel = 1;
                extraStep = 0;
                return;
            }
            if (roundIdx < CHALLENGE_ROUND_SUBLEVELS.Length)
            {
                targetLevel = CHALLENGE_ROUND_SUBLEVELS[roundIdx][subIdx];
                extraStep = 0;
                return;
            }
            // Rounds 14..24 (floors 53..96): build smoothly upward from official Round 13 ceiling (lv199).
            targetLevel = 199;
            extraStep = (roundIdx - CHALLENGE_ROUND_SUBLEVELS.Length) * 3 + subIdx + 1;
        }

        private static void RestoreChallengeMainlandLevelOverride()
        {
            if (_patchedChallengeStageId > 0)
            {
                try
                {
                    MainlandDesc md = ChapterDataCache.GetMainlandDescByID(_patchedChallengeStageId);
                    if (md != null)
                    {
                        md.wLevel = (ushort)_patchedChallengeOrigWLevel;
                    }
                }
                catch
                {
                }
                _patchedChallengeStageId = 0;
                _patchedChallengeOrigWLevel = 0;
            }
            _activeChallengeTargetLevel = 0;
            _activeChallengeSafeSpawnLevel = 0;
            _activeChallengeExtraStep = 0;
        }

        private static void ApplyChallengeMainlandLevelOverride(int stageId, int nextProgress)
        {
            RestoreChallengeMainlandLevelOverride();
            int targetLv;
            int extraStep;
            ResolveChallengeFloorDifficulty(nextProgress, out targetLv, out extraStep);
            int safeSpawnLv = (targetLv > CHALLENGE_SAFE_SPAWN_LEVEL) ? CHALLENGE_SAFE_SPAWN_LEVEL : targetLv;

            MainlandDesc md = ChapterDataCache.GetMainlandDescByID(stageId);
            if (md != null)
            {
                _patchedChallengeStageId = stageId;
                _patchedChallengeOrigWLevel = (int)md.wLevel;
                md.wLevel = (ushort)safeSpawnLv;
            }
            _activeChallengeTargetLevel = targetLv;
            _activeChallengeSafeSpawnLevel = safeSpawnLv;
            _activeChallengeExtraStep = extraStep;
        }

        private static int ScaleAttrInt64(int curVal, long num, long den, long extraPct, int maxCap)
        {
            if (curVal <= 0 || den <= 0L) return curVal;
            long scaled = ((long)curVal * num) / den;
            if (extraPct > 100L)
            {
                scaled = (scaled * extraPct) / 100L;
            }
            if (scaled < 1L) scaled = 1L;
            if (scaled > (long)maxCap) scaled = (long)maxCap;
            return (int)scaled;
        }

        private static void ApplyChallengeActorDifficultyScaling(BattleActor actor, int stageId, int resId, int levelOffset)
        {
            if (!GodxModesLocal.ChallengeActive() || actor == null || actor.IsInvalid ||
                actor.actorInfo == null || actor.actorInfo.attrib == null)
            {
                return;
            }
            if (_activeChallengeTargetLevel <= CHALLENGE_SAFE_SPAWN_LEVEL && _activeChallengeExtraStep <= 0)
            {
                return;
            }
            int campId = ActorDataBase.GetRoleCampId(resId);
            if (campId == 1 || IsProtectFriendlyUnit(stageId, resId))
            {
                return;
            }
            CreatureDescCompress cdesc = ActorDataBase.GetCreatureDescDesc(resId);
            if (cdesc != null && cdesc.iNPCTemplateID == -1)
            {
                return;
            }

            int rawLv = _activeChallengeSafeSpawnLevel + levelOffset;
            if (rawLv < CHALLENGE_SAFE_SPAWN_LEVEL) rawLv = CHALLENGE_SAFE_SPAWN_LEVEL;
            if (rawLv > 200) rawLv = 200;

            int desiredLv = _activeChallengeTargetLevel + levelOffset;
            if (desiredLv < CHALLENGE_SAFE_SPAWN_LEVEL) desiredLv = CHALLENGE_SAFE_SPAWN_LEVEL;
            if (desiredLv > 200) desiredLv = 200;

            long den = (long)CHALLENGE_MONSTER_HP_70_TO_200[rawLv - CHALLENGE_SAFE_SPAWN_LEVEL];
            long num = (long)CHALLENGE_MONSTER_HP_70_TO_200[desiredLv - CHALLENGE_SAFE_SPAWN_LEVEL];
            long extraHpPct = 100L + (long)_activeChallengeExtraStep * 8L;
            long extraStatPct = 100L + (long)_activeChallengeExtraStep * 3L;

            ActorAttribute attrib = actor.actorInfo.attrib;
            int newMaxHp = ScaleAttrInt64(attrib.GetAttrValue(AttrType.EN_ATTR_MAX_HP), num, den, extraHpPct, 500000000);
            int newAtk = ScaleAttrInt64(attrib.GetAttrValue(AttrType.EN_ATTR_ATK), num, den, extraStatPct, 20000000);
            int newMag = ScaleAttrInt64(attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC), num, den, extraStatPct, 20000000);
            int newArm = ScaleAttrInt64(attrib.GetAttrValue(AttrType.EN_ATTR_ARMOR), num, den, extraStatPct, 20000000);
            int newMr = ScaleAttrInt64(attrib.GetAttrValue(AttrType.EN_ATTR_MAGIC_DEF), num, den, extraStatPct, 20000000);

            if (newMaxHp > 0)
            {
                attrib.SetAttrValue(AttrType.EN_ATTR_MAX_HP, newMaxHp);
                attrib.SetAttrValue(AttrType.EN_ATTR_HP, newMaxHp);
            }
            if (newAtk > 0) attrib.SetAttrValue(AttrType.EN_ATTR_ATK, newAtk);
            if (newMag > 0) attrib.SetAttrValue(AttrType.EN_ATTR_MAGIC, newMag);
            if (newArm > 0) attrib.SetAttrValue(AttrType.EN_ATTR_ARMOR, newArm);
            if (newMr > 0) attrib.SetAttrValue(AttrType.EN_ATTR_MAGIC_DEF, newMr);

            if (actor.actorInfo.RoleData != null)
            {
                actor.actorInfo.RoleData.Level = (ushort)desiredLv;
            }
        }

        public static bool InterceptGodxNextChallenge(bool unused)
        {
            if (!GodxModesLocal.challenge)
            {
                return true;
            }
            int nextProgress = GodxModesLocal.progress + 1;
            if (nextProgress <= 1)
            {
                ResetChallengeRoundPlan();
            }
            int stageId;
            int secType;
            if (!TrySelectChallengeStageByRound(nextProgress, out stageId, out secType))
            {
                if (nextProgress > CHALLENGE_ROUND_GROUPS.Length * 4)
                {
                    RestoreChallengeMainlandLevelOverride();
                    GodxModesLocal.FinishChallenge();
                    return true;
                }
                return false;
            }
            LoadingArtwork.EndOfflineAdventure();
            ApplyChallengeMainlandLevelOverride(stageId, nextProgress);
            ChapterDataCache.CurEnterMainlandID = stageId;
            if (LoadingArtwork.StartOfflineAdventure(GodxModesLocal.heroes))
            {
                GodxModesLocal.progress = nextProgress;
                GodxModesLocal.map = stageId;
                GodxModesLocal.type = secType;
                GodxModesLocal.settled = false;
                GodxModesLocal.started = Time.realtimeSinceStartup;
                CoreEntry.instance.gameType = EGameType.ChallengelType;
                ChallengeManager challenger = CoreEntry.gameContext.Challenger;
                challenger.mCurrentSection = GodxModesLocal.progress;
                challenger.mCurrentMainlandID = GodxModesLocal.map;
                challenger.mCurrentSectionType = GodxModesLocal.type;
                challenger.mCurrentGlobalScore = GodxModesLocal.score;
                challenger.mLastSectionGlobalScore = GodxModesLocal.score;
                challenger.mHeroList.Clear();
                challenger.mHeroList.AddRange(GodxModesLocal.heroes);
                challenger.mChapterSectionIDList.Clear();
                challenger.mChapterSectionIDList.Add(GodxModesLocal.map);
                LanHooks.BroadcastTyped1("UI_RegBackImp", (Callback)null);
                Messenger.Broadcast("UI_StartPveBattle");
                GodxModesLocal.transition = GodxModesLocal.progress > 1;
                CoreEntry.transActionMgr.ChangeScene(SceneType.MobaPveEntry, "MobaPveEntry", false);
            }
            else
            {
                RestoreChallengeMainlandLevelOverride();
            }
            return true;
        }

        // ==================== W4-2: Native Offline PVE/Challenge Revive & Blessing/Skill Sync ====================
        private static bool _offlineAllDeadDialogOpen = false;
        private static bool _offlineReviveCancelled = false;
        private static int _offlineReviveUsedCount = 0;
        private const int OfflineReviveMaxCount = 99;
        private const int OfflineReviveCostDiamond = 0;

        public static void ResetOfflineReviveState()
        {
            _offlineAllDeadDialogOpen = false;
            _offlineReviveCancelled = false;
            _offlineReviveUsedCount = 0;
        }

        private static bool IsOfflinePveOrChallengeBattle()
        {
            if (WemobaLanSession.IsOnlineGame) return false;
            return LoadingArtwork.OfflineAdventureActive() || GodxModesLocal.ChallengeActive();
        }

        public static void OnPostBindAdventurePlayer(Battle battle)
        {
            ResetOfflineReviveState();
            if (battle == null || !IsOfflinePveOrChallengeBattle()) return;
            if (battle.BlueTeam == null || battle.BlueTeam.Members == null) return;

            try
            {
                BattlePropsEffect blessEff = null;
                if (CoreEntry.instance != null && CoreEntry.instance.battleBlessWare > 0u)
                {
                    blessEff = BagCache.GetPropsEffectByID(CoreEntry.instance.battleBlessWare);
                }

                List<BattleActor> members = battle.BlueTeam.Members;
                for (int i = 0; i < members.Count; i++)
                {
                    BattleActor actor = members[i];
                    if (actor == null || !actor.IsHero() || actor.actorInfo == null) continue;

                    // 1. Apply Challenge/PVE pre-battle blessing attributes (dwBlessWare, iAddType == 2)
                    if (blessEff != null && blessEff.iAddType == 2 && blessEff.astEffectList != null && actor.actorInfo.attrib != null)
                    {
                        for (int j = 0; j < blessEff.astEffectList.Length; j++)
                        {
                            BattlePropsEffectOne av = blessEff.astEffectList[j];
                            if (av != null && av.iAttrType > 0 && av.iValue > 0)
                            {
                                actor.actorInfo.attrib.IncAttrMul((AttrType)av.iAttrType, av.iValue);
                            }
                        }
                        int maxHp = actor.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                        int maxMp = actor.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_MP);
                        if (maxHp > 0) actor.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_HP, maxHp);
                        if (maxMp > 0) actor.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_MP, maxMp);
                    }

                    // 2. Sync PVE/Challenge skill levels for Growth35 max-level heroes (spawned at level 1 before Growth35.Apply)
                    if (actor.actorInfo.RoleData != null && actor.actorInfo.RoleData.Level >= 15 && actor.actorInfo.RoleData.Spells != null)
                    {
                        List<HeroSpellInfo> spells = actor.actorInfo.RoleData.Spells;
                        for (int s = 0; s < spells.Count; s++)
                        {
                            HeroSpellInfo sp = spells[s];
                            if (sp == null) continue;
                            ushort targetLv = sp.IsXP() ? (ushort)3 : (ushort)4;
                            if (sp.Level < targetLv)
                            {
                                sp.Level = targetLv;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] OnPostBindAdventurePlayer failed: " + ex.Message);
            }
        }

        private static void ResetPveSingleSpawnRepairState(PVESingleBattle battle)
        {
            _repairedSpawnBattle = battle;
            _repairedBatchFlags = null;
            _stageEnemyHomes.Clear();
            _protectBattleRef = battle;
            _protectFriendlyActors.Clear();
        }

        private static bool IsNonBlockingInvincibleOrTrapActor(int resId, BattleActor actor)
        {
            if (actor == null) return false;
            // 8119 = Rocket Launcher (iType=2, iInitialBuffID=17 buff_wudi01 permanent invincible hazard)
            if (resId == 8119) return true;
            // Never exclude Bosses (ActorType == 3); some Bosses temporarily spawn with Buff 17 during intros
            if (actor.ActorType == 3) return false;
            if (actor.ActorType == 2)
            {
                CreatureDescCompress cdesc = ActorDataBase.GetCreatureDescDesc(resId);
                if (cdesc != null && (cdesc.iNoSelectFlag == 2 || cdesc.iInitialBuffID == 17))
                {
                    return true;
                }
            }
            return false;
        }

        private static int ResolveTowerOrBaseAiId(PVESingleBattleCreator creator, BatchConfig batch, CreatureDescCompress cdesc, BattleObjType objType)
        {
            if (batch != null && batch.stAIConfig != null && batch.stAIConfig.iID > 0)
            {
                return batch.stAIConfig.iID;
            }
            if (cdesc != null)
            {
                if (cdesc.iBattleAI1 > 0) return cdesc.iBattleAI1;
                if (cdesc.iInitAIType > 0) return cdesc.iInitAIType;
            }
            if (objType == BattleObjType.EN_ACT_TYPE_TOWER)
            {
                int id = (creator != null) ? creator.GetTowerAIID(cdesc != null ? cdesc.iResID : 0) : 0;
                return id > 0 ? id : AIBattleSetting.GetPvpMobaTowerAIID();
            }
            if (objType == BattleObjType.EN_ACT_TYPE_HOME)
            {
                return (creator != null) ? creator.GetBaseAIID(cdesc != null ? cdesc.iResID : 0) : 0;
            }
            return 0;
        }

        private static bool IsActorDeadSafe(BattleActor actor)
        {
            if (actor == null || actor.IsInvalid || actor.actorInfo == null) return true;
            if (actor.actorInfo.IsDead()) return true;
            if (actor.actorInfo.attrib != null && actor.actorInfo.attrib.GetAttrValue(AttrType.EN_ATTR_HP) <= 0)
            {
                return true;
            }
            return false;
        }

        private static void ForceMarkAllAdventureWavesCleared(PVESingleBattle battle)
        {
            if (battle == null || LoadingArtwork.adventureSpawnBattle != battle) return;
            LoadingArtwork.adventureSpawnFailed = false;
            LoadingArtwork.adventureHasCombatants = true;

            if (LoadingArtwork.adventureGroupStartedAt != null)
            {
                for (int g = 0; g < LoadingArtwork.adventureGroupStartedAt.Length; g++)
                {
                    if (LoadingArtwork.adventureGroupStartedAt[g] < 0)
                    {
                        LoadingArtwork.adventureGroupStartedAt[g] = 0;
                    }
                    if (LoadingArtwork.adventureGroupAreaEntered != null && g < LoadingArtwork.adventureGroupAreaEntered.Length)
                    {
                        LoadingArtwork.adventureGroupAreaEntered[g] = true;
                    }
                }
            }
            if (LoadingArtwork.adventureBatchSpawned != null)
            {
                for (int g = 0; g < LoadingArtwork.adventureBatchSpawned.Length; g++)
                {
                    bool[] spawnedRow = LoadingArtwork.adventureBatchSpawned[g];
                    BattleActor[] actorRow = (LoadingArtwork.adventureBatchActors != null && g < LoadingArtwork.adventureBatchActors.Length)
                        ? LoadingArtwork.adventureBatchActors[g] : null;
                    int[] idRow = (LoadingArtwork.adventureBatchActorIds != null && g < LoadingArtwork.adventureBatchActorIds.Length)
                        ? LoadingArtwork.adventureBatchActorIds[g] : null;
                    if (spawnedRow == null) continue;
                    for (int j = 0; j < spawnedRow.Length; j++)
                    {
                        spawnedRow[j] = true;
                        if (actorRow != null && j < actorRow.Length) actorRow[j] = null;
                        if (idRow != null && j < idRow.Length) idRow[j] = 0;
                    }
                }
            }
        }

        private static void TriggerProtectOrHomeDefeatSettlement(PVESingleBattle battle)
        {
            if (battle == null || battle.IsPVEGameFinished()) return;
            if (GodxModesLocal.ChallengeActive())
            {
                GodxModesLocal.FinishChallenge();
                return;
            }
            BattleInfo battleInfo = (CoreEntry.gameContext != null) ? CoreEntry.gameContext.battleInfo : null;
            if (battleInfo == null || battleInfo.mainlandFinishRes != null) return;

            int stageId = LoadingArtwork.offlineAdventureStage > 0
                ? LoadingArtwork.offlineAdventureStage
                : ChapterDataCache.CurEnterMainlandID;
            CSMainlandFinishRes finishRes = new CSMainlandFinishRes();
            finishRes.wMainlandID = (ushort)stageId;
            finishRes.bStar = 0;

            BattleTimer timer = battle.GetBattleTimer();
            battleInfo.battleTime = (timer == null) ? 0f : (Time.time - timer.StartTime);
            battleInfo.mainlandFinishTime = Time.realtimeSinceStartup;
            BattleRatingPointSystem rating = battle.GetBattleRatingPointSystem();
            if (rating != null) rating.OnEndRating();
            battleInfo.mainlandFinishRes = finishRes;
            battle.SetPVEGameFinished();
        }

        private static bool RepairOfflineAdventureSpawnsAndObjectives(Battle b)
        {
            PVESingleBattle battle = b as PVESingleBattle;
            if (battle == null || LoadingArtwork.adventureSpawnBattle != battle)
            {
                return false;
            }
            MobaPveConfig desc = battle.GroupSpawnDesc;
            if (desc == null || desc.iGourpCnt <= 0 || LoadingArtwork.adventureBatchSpawned == null)
            {
                return false;
            }

            if (_repairedSpawnBattle != battle ||
                _repairedBatchFlags == null ||
                _repairedBatchFlags.Length != desc.iGourpCnt)
            {
                ResetPveSingleSpawnRepairState(battle);
                _repairedBatchFlags = new bool[desc.iGourpCnt][];
                for (int g = 0; g < desc.iGourpCnt; g++)
                {
                    int bCnt = (desc.astGourpList != null && g < desc.astGourpList.Length && desc.astGourpList[g] != null)
                        ? desc.astGourpList[g].iBatchCnt
                        : 0;
                    _repairedBatchFlags[g] = new bool[bCnt];
                }
            }

            if (LoadingArtwork.adventureSpawnFailed)
            {
                LoadingArtwork.adventureSpawnFailed = false;
            }

            PVESingleBattleCreator creator = battle.Creator as PVESingleBattleCreator;
            int stageId = ChapterDataCache.CurEnterMainlandID;
            if (stageId <= 0) stageId = LoadingArtwork.offlineAdventureStage;
            MainlandDesc stageDesc = ChapterDataCache.GetMainlandDescByID(stageId);
            int baseStageLevel = (stageDesc != null && stageDesc.wLevel > 0) ? (int)stageDesc.wLevel : 1;

            for (int g = 0; g < desc.iGourpCnt && g < LoadingArtwork.adventureBatchSpawned.Length; g++)
            {
                GroupConfig grp = (desc.astGourpList != null && g < desc.astGourpList.Length) ? desc.astGourpList[g] : null;
                bool[] spawnedRow = LoadingArtwork.adventureBatchSpawned[g];
                bool[] repairedRow = _repairedBatchFlags[g];
                BattleActor[] actorRow = LoadingArtwork.adventureBatchActors[g];
                int[] actorIdRow = LoadingArtwork.adventureBatchActorIds[g];
                int[] resIdRow = LoadingArtwork.adventureBatchResourceIds[g];
                if (grp == null || spawnedRow == null || repairedRow == null || actorRow == null) continue;

                for (int j = 0; j < grp.iBatchCnt && j < spawnedRow.Length && j < repairedRow.Length; j++)
                {
                    if (!spawnedRow[j] || repairedRow[j]) continue;
                    repairedRow[j] = true;

                    BatchConfig batch = (grp.astBatchList != null && j < grp.astBatchList.Length) ? grp.astBatchList[j] : null;
                    if (batch == null) continue;

                    BattleActor existing = (j < actorRow.Length) ? actorRow[j] : null;
                    int resId = (resIdRow != null && j < resIdRow.Length && resIdRow[j] > 0) ? resIdRow[j] : batch.iResID;

                    if (existing != null)
                    {
                        if (IsNonBlockingInvincibleOrTrapActor(resId, existing))
                        {
                            actorRow[j] = null;
                            if (actorIdRow != null && j < actorIdRow.Length) actorIdRow[j] = 0;
                        }
                        else
                        {
                            ApplyChallengeActorDifficultyScaling(existing, stageId, resId, grp.chLevelOffset);
                        }
                        continue;
                    }

                    if (resId <= 0) continue;
                    CreatureDescCompress cdesc = ActorDataBase.GetCreatureDescDesc(resId);
                    if (cdesc == null) continue;

                    BattleObjType objType = ActorDataBase.GetMonsterType(resId);
                    if (objType != BattleObjType.EN_ACT_TYPE_TOWER &&
                        objType != BattleObjType.EN_ACT_TYPE_HOME &&
                        objType != BattleObjType.EN_ACT_TYPE_SPELLFIELD)
                    {
                        continue;
                    }

                    try
                    {
                        Vector3 worldPos = (battle.mMeshMap != null)
                            ? battle.mMeshMap.ConvertServerPosToClient(batch.stPosition.X, batch.stPosition.Z)
                            : new Vector3(batch.stPosition.X / 10000f, 0f, batch.stPosition.Z / 10000f);
                        LogicVector3 pos = LogicVector3.FromFloat(worldPos);
                        int dir = (batch.stRotation != null) ? batch.stRotation.Y : 0;
                        int level = Math.Max(1, baseStageLevel + grp.chLevelOffset);
                        int nextActorId = battle.ActorManager.NextActorId;
                        int campId = ActorDataBase.GetRoleCampId(resId);

                        BattleActor spawned = null;
                        bool isFriendly = false;

                        if (objType == BattleObjType.EN_ACT_TYPE_SPELLFIELD)
                        {
                            if (Battle.IsMagicField(resId))
                            {
                                BattleTeam fieldTeam = (campId == 1)
                                    ? battle.BlueTeam
                                    : ((campId == 2) ? battle.RedTeam : (battle.WhiteTeam ?? battle.RedTeam));
                                if (fieldTeam != null)
                                {
                                    int aiId = ResolveTowerOrBaseAiId(creator, batch, cdesc, objType);
                                    spawned = fieldTeam.CreateMagicFieldImp(resId, nextActorId, aiId, pos, dir, null, level);
                                }
                            }
                        }
                        else
                        {
                            isFriendly = (campId == 1) || IsProtectFriendlyUnit(stageId, resId);
                            BattleTeam targetTeam = isFriendly ? battle.BlueTeam : battle.RedTeam;
                            if (targetTeam != null)
                            {
                                int aiId = ResolveTowerOrBaseAiId(creator, batch, cdesc, objType);
                                if (objType == BattleObjType.EN_ACT_TYPE_TOWER)
                                {
                                    BuildingInfo.BuildingType bType = isFriendly
                                        ? BuildingInfo.BuildingType.BlueTower
                                        : BuildingInfo.BuildingType.RedTower;
                                    BattleTower tower = targetTeam.CreateTower(resId, nextActorId, aiId, pos, dir, bType, null, level);
                                    if (tower != null) LanHooks.EnsureTowerAiReady(tower);
                                    spawned = tower;
                                }
                                else
                                {
                                    spawned = targetTeam.CreateBase(resId, nextActorId, aiId, pos, dir, BuildingInfo.BuildingType.Invalid, null, level);
                                }
                            }
                        }

                        if (spawned == null || spawned.actorInfo == null) continue;

                        if (creator != null)
                        {
                            creator.AddActor(nextActorId, spawned, 0uL, 0uL);
                            spawned.EnableAI(true);
                            creator.OnSynPveHDCreate(batch.iUid);
                            creator.OnSynPveActorEventCreate(spawned, batch.iUid);
                        }
                        else
                        {
                            spawned.EnableAI(true);
                        }

                        if (objType == BattleObjType.EN_ACT_TYPE_SPELLFIELD) continue;

                        if (isFriendly)
                        {
                            _protectFriendlyActors.Add(spawned);
                        }
                        else
                        {
                            ApplyChallengeActorDifficultyScaling(spawned, stageId, resId, grp.chLevelOffset);
                            LoadingArtwork.adventureHasCombatants = true;
                            actorRow[j] = spawned;
                            if (actorIdRow != null && j < actorIdRow.Length) actorIdRow[j] = nextActorId;
                            if (resIdRow != null && j < resIdRow.Length) resIdRow[j] = resId;
                            if (objType == BattleObjType.EN_ACT_TYPE_HOME)
                            {
                                _stageEnemyHomes.Add(spawned);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[WemobaCampaign] RepairOfflineAdventureSpawns failed resId=" + resId + ": " + ex.Message);
                    }
                }
            }

            // 1. Enemy crystal destroyed -> immediate victory settlement
            if (_stageEnemyHomes.Count > 0)
            {
                bool anyEnemyHomeAlive = false;
                for (int i = 0; i < _stageEnemyHomes.Count; i++)
                {
                    if (!IsActorDeadSafe(_stageEnemyHomes[i]))
                    {
                        anyEnemyHomeAlive = true;
                        break;
                    }
                }
                if (!anyEnemyHomeAlive)
                {
                    ForceMarkAllAdventureWavesCleared(battle);
                    return false;
                }
            }

            // 2. Friendly crystal destroyed -> defeat settlement
            for (int i = 0; i < _protectFriendlyActors.Count; i++)
            {
                BattleActor ally = _protectFriendlyActors[i];
                if (ally != null && ((ally is BattleBase) || ally.ActorType == (int)BattleActorType.BattleActorTypeBase))
                {
                    if (IsActorDeadSafe(ally))
                    {
                        TriggerProtectOrHomeDefeatSettlement(battle);
                        return true;
                    }
                }
            }

            return false;
        }

        public static bool ForceUnblockPveSandboxClear(Battle battle, int killedCount)
        {
            PVEMobaBattle mobaBattle = battle as PVEMobaBattle;
            if (mobaBattle != null && !mobaBattle.IsPVEGameFinished() && !_pveMobaSettled)
            {
                if (IsTeamHomeDestroyed(mobaBattle.RedTeam))
                {
                    SettlePveMobaBattle(mobaBattle, true);
                    return true;
                }
                return false;
            }

            PVESingleBattle single = battle as PVESingleBattle;
            if (single == null || LoadingArtwork.adventureSpawnBattle != single)
            {
                return false;
            }

            RepairOfflineAdventureSpawnsAndObjectives(single);
            LoadingArtwork.adventureSpawnFailed = false;

            if (_stageEnemyHomes.Count > 0)
            {
                bool anyHomeAlive = false;
                for (int i = 0; i < _stageEnemyHomes.Count; i++)
                {
                    if (!IsActorDeadSafe(_stageEnemyHomes[i]))
                    {
                        anyHomeAlive = true;
                        break;
                    }
                }
                if (!anyHomeAlive)
                {
                    ForceMarkAllAdventureWavesCleared(single);
                    return true;
                }
            }

            if (killedCount == 0 && !LoadingArtwork.AdventureWavesCleared(single))
            {
                bool unlockedPendingArea = false;
                if (LoadingArtwork.adventureGroupAreaEntered != null && LoadingArtwork.adventureGroupStartedAt != null)
                {
                    for (int g = 0; g < LoadingArtwork.adventureGroupStartedAt.Length; g++)
                    {
                        if (LoadingArtwork.adventureGroupStartedAt[g] < 0 &&
                            g < LoadingArtwork.adventureGroupAreaEntered.Length &&
                            !LoadingArtwork.adventureGroupAreaEntered[g])
                        {
                            LoadingArtwork.adventureGroupAreaEntered[g] = true;
                            unlockedPendingArea = true;
                        }
                    }
                }
                if (!unlockedPendingArea)
                {
                    ForceMarkAllAdventureWavesCleared(single);
                    return true;
                }
            }

            return false;
        }

        public static bool InterceptOfflineAllDeadSettlement(Battle b)
        {
            if (b == null || !IsOfflinePveOrChallengeBattle() || b.IsPVEGameFinished() || TransAction.IsLoading)
            {
                return false;
            }
            if (RepairOfflineAdventureSpawnsAndObjectives(b))
            {
                return true;
            }
            // Sandbox auto-revive rescues team before native revive popup or defeat settlement runs
            WemobaPveSandbox.OnPreTickAdventureSettlement(b);

            if (b.BlueTeam == null || b.BlueTeam.Members == null || b.BlueTeam.Members.Count == 0)
            {
                return false;
            }
            if (GodxModesLocal.TeamAlive(b.BlueTeam))
            {
                _offlineAllDeadDialogOpen = false;
                _offlineReviveCancelled = false;
                return false;
            }
            if (_offlineReviveCancelled)
            {
                return false;
            }
            if (_offlineAllDeadDialogOpen)
            {
                return true;
            }

            bool isChallenge = GodxModesLocal.ChallengeActive();
            if (isChallenge && CoreEntry.gameContext != null && CoreEntry.gameContext.Challenger != null)
            {
                ChallengeManager cm = CoreEntry.gameContext.Challenger;
                cm.mHeroReviveCount = _offlineReviveUsedCount;
                cm.mHeroReviveMaxCount = OfflineReviveMaxCount;
                cm.mHeroAllReviveDimond = OfflineReviveCostDiamond;
            }

            _offlineAllDeadDialogOpen = true;
            try
            {
                b.OnBattlePause(true, 0f);
                BattleActorEventDispatch disp = b.GetBattleActorEventDispatch();
                if (disp != null)
                {
                    disp.OnAllDead(isChallenge, isChallenge ? 10 : OfflineReviveCostDiamond);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCampaign] Open native revive dialog failed: " + ex.Message);
                _offlineAllDeadDialogOpen = false;
                _offlineReviveCancelled = true;
                return false;
            }
            return true;
        }

        public static void OnPostPveHeroDead(BattleActor owner)
        {
            if (owner == null || !owner.IsHero() || WemobaLanSession.IsOnlineGame || !GodxModesLocal.ChallengeActive())
            {
                return;
            }
            Moba.BattlePlayer ctrlPlayer = BattleUitls.GetControlPlayer();
            if (ctrlPlayer == null || !ctrlPlayer.IsSameTeam(owner))
            {
                return;
            }
            if (CoreEntry.gameContext != null && CoreEntry.gameContext.Challenger != null)
            {
                CoreEntry.gameContext.Challenger.SetHeroDeadInfo(
                    owner.ActorId,
                    2,
                    OfflineReviveCostDiamond,
                    _offlineReviveUsedCount,
                    OfflineReviveMaxCount,
                    _offlineReviveUsedCount
                );
            }
        }

        public static bool InterceptOfflinePveReviveRequest(int type, int objId)
        {
            if (!IsOfflinePveOrChallengeBattle())
            {
                return false;
            }
            Battle b = BattleUitls.CurrentBattle;
            if (b == null || b.BlueTeam == null || b.BlueTeam.Members == null)
            {
                return true;
            }

            Vector3 anchorPos = Vector3.zero;
            bool hasAnchor = false;
            List<BattleActor> members = b.BlueTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a != null && a.IsHero() && a.actorInfo != null && !a.actorInfo.IsDead())
                {
                    anchorPos = a.GetActorPosition();
                    hasAnchor = true;
                    break;
                }
            }

            int revivedCount = 0;
            BattleActor firstRevived = null;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || !a.IsHero() || a.actorInfo == null || !a.actorInfo.IsDead())
                {
                    continue;
                }
                if (type == 0 && a.ActorId != objId)
                {
                    continue;
                }
                a.Respawn();
                if (hasAnchor)
                {
                    a.SetActorPosition(anchorPos);
                }
                else if (a.actorInfo != null)
                {
                    a.SetActorPosition(a.actorInfo.m_SpawnPos.ToFloat());
                }
                if (a.actorInfo != null)
                {
                    a.actorInfo.deadAndHide = false;
                    if (a.actorInfo.attrib != null)
                    {
                        int maxHp = a.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                        int maxMp = a.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_MP);
                        if (maxHp > 0) a.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_HP, maxHp);
                        if (maxMp > 0) a.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_MP, maxMp);
                    }
                    LanHooks.BroadcastTyped1("BloodChanged", a.actorInfo);
                }
                if (firstRevived == null) firstRevived = a;
                revivedCount++;
            }

            if (revivedCount > 0)
            {
                _offlineReviveUsedCount++;
                _offlineAllDeadDialogOpen = false;
                _offlineReviveCancelled = false;

                if (UIManager.Instance != null)
                {
                    UIManager.Instance.DisableInterface("PVEAllReviveDialog");
                    UIManager.Instance.DisableInterface("ChallengeAllDeadDialog");
                }
                b.OnBattlePause(false, 0f);

                if (GodxModesLocal.ChallengeActive() && CoreEntry.gameContext != null && CoreEntry.gameContext.Challenger != null)
                {
                    int targetId = (type == 0) ? objId : (firstRevived != null ? firstRevived.ActorId : 0);
                    CoreEntry.gameContext.Challenger.SetHeroDeadInfo(
                        targetId, 2, OfflineReviveCostDiamond,
                        _offlineReviveUsedCount, OfflineReviveMaxCount, _offlineReviveUsedCount);
                    LanHooks.BroadcastTyped1("Event_Battle_Is_Hero_AllDead", (object)false);
                }
                WemobaPveSandbox.RebindAllPlaySkillActorInfos();
                TipsMgr.ShowSysTips("复活成功！", null, string.Empty, 1.5f);
            }
            return true;
        }

        public static bool InterceptOfflinePveCancelReviveReq()
        {
            if (!IsOfflinePveOrChallengeBattle())
            {
                return false;
            }
            _offlineAllDeadDialogOpen = false;
            _offlineReviveCancelled = true;
            if (UIManager.Instance != null)
            {
                UIManager.Instance.DisableInterface("PVEAllReviveDialog");
                UIManager.Instance.DisableInterface("ChallengeAllDeadDialog");
            }
            Battle b = BattleUitls.CurrentBattle;
            if (b != null)
            {
                b.OnBattlePause(false, 0f);
            }
            return true;
        }
    }
}
