using System;
using System.Collections.Generic;
using System.Reflection;
using MAMI;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using MobaResDBMeta;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// W4-3: 离线 PVE 闯关 / 挑战模式专属沙盒 + 3 相同英雄（克隆出战）全链路支持。
    /// 严格遵守 Unity 4.7 / Mono 2.0 规范：
    /// - 零跨模块泛型 MethodSpec（使用 typeof(...) / LanHooks.BroadcastTyped1）
    /// - 零新增 MonoBehaviour 子类（纯 UIEventListener.VoidDelegate 回调）
    /// - 零 System.Core / LINQ、零 OnGUI、零 new Font()、零 Delegate.op_Equality
    /// - 严格离线门禁：!WemobaLanSession.IsOnlineGame && (BattleUitls.IsPVEMode() || GodxModesLocal.ChallengeActive())
    /// </summary>
    public static class WemobaPveSandbox
    {
        // ==================== 持久化沙盒配置（挑战换层保留，回大厅清零） ====================
        private static readonly int[] HpMultOptions = new int[] { 1, 2, 5, 10 };
        private static readonly int[] AtkMultOptions = new int[] { 1, 2, 5 };
        private static readonly float[] SpeedOptions = new float[] { 1f, 2f, 4f };

        private static int _hpMultIdx = 0;       // 0=1x, 1=2x, 2=5x, 3=10x
        private static int _atkMultIdx = 0;      // 0=1x, 1=2x, 2=5x
        private static int _speedIdx = 0;        // 0=1x, 1=2x, 2=4x
        private static bool _godMode = false;
        private static bool _noCdFullMp = false;
        // 0 = 关, 1 = 1秒原地复活, 2 = 即时原地复活
        private static int _autoReviveMode = 0;
        private static bool _paused = false;

        // ==================== 单局运行态（每层/每局独立重置） ====================
        private static readonly Dictionary<int, int> _appliedHpBp = new Dictionary<int, int>();
        private static readonly Dictionary<int, int> _appliedAtkBp = new Dictionary<int, int>();
        private static readonly Dictionary<int, float> _deadAtRealtime = new Dictionary<int, float>();
        private static int _tickCounter = 0;
        private static bool _skillRebindDirty = false;
        private static PVEHeroSelecetCtrl _activeSelectCtrl = null;

        // ==================== NGUI 沙盒面板引用 ====================
        private static GameObject _hudRoot;
        private static GameObject _drawerPanel;
        private static bool _drawerOpen = false;
        private static Font _cachedTtfFont;
        private static UIFont _cachedUiFont;
        private static Texture2D _whiteTex;

        private static UILabel _lblHpMult;
        private static UILabel _lblAtkMult;
        private static UILabel _lblGod;
        private static UILabel _lblNoCd;
        private static UILabel _lblAutoRevive;
        private static UILabel _lblPause;
        private static UILabel _lblSpeed;

        // 反射缓存（仅私有成员访问，零跨模块泛型）
        private static FieldInfo _fiPlaySkillActorInfo;
        private static bool _fiPlaySkillChecked;

        // ==================== 严格离线门禁 ====================

        public static bool IsOfflinePveOrChallenge()
        {
            if (WemobaLanSession.IsOnlineGame) return false;
            try
            {
                if (GodxModesLocal.ChallengeActive()) return true;
                if (BattleUitls.IsPVEMode()) return true;
                if (MobaGameType.gameType == GameType.PVE) return true;
            }
            catch
            {
            }
            return false;
        }

        public static bool IsOfflinePveSelectScene()
        {
            if (WemobaLanSession.IsOnlineGame) return false;
            try
            {
                if (GodxModesLocal.ChallengeActive() || GodxModesLocal.challenge) return true;
                if (CoreEntry.instance != null)
                {
                    EGameType gt = CoreEntry.instance.gameType;
                    if (gt == EGameType.PveType || gt == EGameType.ChallengelType)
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

        public static bool ShouldSkipLocalDriverUpdate()
        {
            if (!_paused) return false;
            if (!IsOfflinePveOrChallenge())
            {
                _paused = false;
                return false;
            }
            if (Time.timeScale != 0f)
            {
                Time.timeScale = 0f;
            }
            return true;
        }

        // ==================== 生命周期与挑战跨层持久化 ====================

        public static void OnBattleExit()
        {
            _appliedHpBp.Clear();
            _appliedAtkBp.Clear();
            _deadAtRealtime.Clear();
            _tickCounter = 0;
            _skillRebindDirty = false;
            _paused = false;
            DestroyHudQuietly();

            // 若处于挑战模式换层过渡期（challenge && transition），保留所有沙盒倍率与开关！
            bool keepAcrossChallengeFloor = false;
            try
            {
                if (!WemobaLanSession.IsOnlineGame && GodxModesLocal.challenge && GodxModesLocal.transition)
                {
                    keepAcrossChallengeFloor = true;
                }
            }
            catch
            {
            }

            if (keepAcrossChallengeFloor)
            {
                Time.timeScale = 1f;
                return;
            }

            ResetAllConfig();
        }

        public static void ResetAllConfig()
        {
            _hpMultIdx = 0;
            _atkMultIdx = 0;
            _speedIdx = 0;
            _godMode = false;
            _noCdFullMp = false;
            _autoReviveMode = 0;
            _paused = false;
            _drawerOpen = false;
            _appliedHpBp.Clear();
            _appliedAtkBp.Clear();
            _deadAtRealtime.Clear();
            Time.timeScale = 1f;
        }

        public static void OnGamePlayPveAwake(GamePlayPVE gp)
        {
            if (gp == null || !IsOfflinePveOrChallenge()) return;
            try
            {
                EnsureHudBuilt(gp.gameObject);
                ApplyTimeScale();
                RefreshAllButtonLabels();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaPveSandbox] OnGamePlayPveAwake failed: " + ex.Message);
            }
        }

        public static void OnGamePlayUpdate()
        {
            if (!IsOfflinePveOrChallenge()) return;

            if (_skillRebindDirty)
            {
                _skillRebindDirty = false;
                RebindAllPlaySkillActorInfos();
            }

            // 暂停或倍速保活（防止游戏内弹窗把 timeScale 改回 1）
            if (!_paused && _speedIdx > 0)
            {
                float target = SpeedOptions[_speedIdx];
                if (Mathf.Abs(Time.timeScale - target) > 0.01f && Time.timeScale > 0.01f)
                {
                    Time.timeScale = target;
                }
            }
        }

        // ==================== 战斗主循环：倍率 / 无敌 / 无CD / 自动复活 ====================

        public static void OnLocalDriverTick()
        {
            if (!IsOfflinePveOrChallenge()) return;
            if (_paused) return;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null || battle.BlueTeam == null) return;

            _tickCounter++;

            if (_hpMultIdx > 0 || _atkMultIdx > 0 || _appliedHpBp.Count > 0 || _appliedAtkBp.Count > 0)
            {
                if ((_tickCounter % 5) == 1)
                {
                    ApplyMultipliersToAllies(battle);
                }
            }

            if (_godMode)
            {
                ApplyGodModeToAllies(battle);
            }

            if (_noCdFullMp && (_tickCounter % 3) == 0)
            {
                ApplyNoCdAndFullMpToAllies(battle);
            }

            if (_autoReviveMode > 0)
            {
                TickAutoRevive(battle, false);
            }
        }

        /// <summary>
        /// 注入于 TickChallenge / TickAdventureSettlement 入口前置：
        /// 当沙盒开启「无限复活」且全队阵亡时，抢在判负前原地满血拉起。
        /// </summary>
        public static void OnPreTickAdventureSettlement(Battle battle)
        {
            if (battle == null || !IsOfflinePveOrChallenge()) return;
            if (_autoReviveMode <= 0) return;
            if (battle.BlueTeam == null || battle.BlueTeam.Members == null) return;

            bool anyAlive = false;
            bool anyHeroDead = false;
            List<BattleActor> members = battle.BlueTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || !a.IsHero() || a.actorInfo == null) continue;
                if (a.actorInfo.IsDead())
                {
                    anyHeroDead = true;
                }
                else
                {
                    anyAlive = true;
                }
            }

            if (!anyHeroDead) return;

            if (!anyAlive || _autoReviveMode == 2)
            {
                TickAutoRevive(battle, true);
            }
        }

        private static void ApplyMultipliersToAllies(Battle battle)
        {
            if (battle == null || battle.BlueTeam == null || battle.BlueTeam.Members == null) return;
            int targetHpBp = (HpMultOptions[_hpMultIdx] - 1) * 10000;
            int targetAtkBp = (AtkMultOptions[_atkMultIdx] - 1) * 10000;

            List<BattleActor> members = battle.BlueTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || !a.IsHero() || a.actorInfo == null || a.actorInfo.attrib == null) continue;

                int aid = a.ActorId;
                ActorAttribute attrib = a.actorInfo.attrib;

                int prevHpBp = 0;
                _appliedHpBp.TryGetValue(aid, out prevHpBp);
                if (prevHpBp != targetHpBp)
                {
                    int oldMax = attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                    int oldCur = attrib.GetAttr(AttrType.EN_ATTR_HP);
                    float ratio = (oldMax > 0) ? Mathf.Clamp01((float)oldCur / (float)oldMax) : 1f;

                    int deltaHpBp = targetHpBp - prevHpBp;
                    attrib.IncAttrMul(AttrType.EN_ATTR_MAX_HP, deltaHpBp);
                    _appliedHpBp[aid] = targetHpBp;

                    int newMax = attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                    if (!a.actorInfo.IsDead() && newMax > 0)
                    {
                        int newCur = Mathf.Clamp(Mathf.RoundToInt(newMax * ratio), 1, newMax);
                        attrib.SetAttrBase(AttrType.EN_ATTR_HP, newCur);
                        BroadcastBloodChanged(a.actorInfo);
                    }
                }

                int prevAtkBp = 0;
                _appliedAtkBp.TryGetValue(aid, out prevAtkBp);
                if (prevAtkBp != targetAtkBp)
                {
                    int deltaAtkBp = targetAtkBp - prevAtkBp;
                    attrib.IncAttrMul(AttrType.EN_ATTR_ATK, deltaAtkBp);
                    attrib.IncAttrMul(AttrType.EN_ATTR_MAGIC, deltaAtkBp);
                    _appliedAtkBp[aid] = targetAtkBp;
                }
            }
        }

        private static void ApplyGodModeToAllies(Battle battle)
        {
            List<BattleActor> members = battle.BlueTeam.Members;
            if (members == null) return;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || !a.IsHero() || a.actorInfo == null || a.actorInfo.attrib == null) continue;
                if (a.actorInfo.IsDead()) continue;

                ActorAttribute attrib = a.actorInfo.attrib;
                int maxHp = attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                int curHp = attrib.GetAttr(AttrType.EN_ATTR_HP);
                if (maxHp > 0 && curHp < maxHp)
                {
                    attrib.SetAttrBase(AttrType.EN_ATTR_HP, maxHp);
                    BroadcastBloodChanged(a.actorInfo);
                }
            }
        }

        private static void ApplyNoCdAndFullMpToAllies(Battle battle)
        {
            List<BattleActor> members = battle.BlueTeam.Members;
            if (members == null) return;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || !a.IsHero() || a.actorInfo == null) continue;
                if (a.actorInfo.IsDead()) continue;

                ActorInfo info = a.actorInfo;
                if (info.attrib != null)
                {
                    int maxMp = info.attrib.GetAttr(AttrType.EN_ATTR_MAX_MP);
                    if (maxMp > 0 && info.attrib.GetAttr(AttrType.EN_ATTR_MP) < maxMp)
                    {
                        info.attrib.SetAttr(AttrType.EN_ATTR_MP, maxMp);
                    }
                }
                if (info.behavior != null && info.behavior.containerArray != null)
                {
                    SkillContainerArray arr = info.behavior.containerArray;
                    ClearContainerCooldown(arr.GetCommon());
                    ClearContainerCooldown(arr.GetTalent());
                    ClearContainerCooldown(arr.GetProps());
                    ClearContainerCooldown(arr.GetPassive());
                }
            }
        }

        private static void ClearContainerCooldown(SkillContainer sc)
        {
            if (sc != null)
            {
                sc.ClearCoolDown();
            }
        }

        private static void TickAutoRevive(Battle battle, bool forceImmediate)
        {
            List<BattleActor> members = battle.BlueTeam.Members;
            if (members == null) return;
            float now = Time.realtimeSinceStartup;
            float delay = (_autoReviveMode == 1) ? 1.0f : 0f;
            bool anyRevived = false;

            for (int i = 0; i < members.Count; i++)
            {
                BattleHero hero = members[i] as BattleHero;
                if (hero == null || hero.actorInfo == null) continue;
                int aid = hero.ActorId;

                if (!hero.actorInfo.IsDead())
                {
                    if (_deadAtRealtime.ContainsKey(aid)) _deadAtRealtime.Remove(aid);
                    continue;
                }

                float deadAt;
                if (!_deadAtRealtime.TryGetValue(aid, out deadAt))
                {
                    deadAt = now;
                    _deadAtRealtime[aid] = deadAt;
                }

                if (forceImmediate || (now - deadAt) >= delay)
                {
                    if (ReviveHeroInPlace(battle, hero))
                    {
                        _deadAtRealtime.Remove(aid);
                        anyRevived = true;
                    }
                }
            }

            if (anyRevived)
            {
                _skillRebindDirty = true;
            }
        }

        public static void ReviveAndHealAllAllies()
        {
            if (!IsOfflinePveOrChallenge()) return;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null || battle.BlueTeam == null || battle.BlueTeam.Members == null) return;

            List<BattleActor> members = battle.BlueTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleHero hero = members[i] as BattleHero;
                if (hero == null || hero.actorInfo == null || hero.actorInfo.attrib == null) continue;
                if (hero.actorInfo.IsDead())
                {
                    ReviveHeroInPlace(battle, hero);
                    _deadAtRealtime.Remove(hero.ActorId);
                }
                else
                {
                    ActorAttribute attrib = hero.actorInfo.attrib;
                    int maxHp = attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                    int maxMp = attrib.GetAttr(AttrType.EN_ATTR_MAX_MP);
                    if (maxHp > 0) attrib.SetAttrBase(AttrType.EN_ATTR_HP, maxHp);
                    if (maxMp > 0) attrib.SetAttrBase(AttrType.EN_ATTR_MP, maxMp);
                    BroadcastBloodChanged(hero.actorInfo);
                }
            }

            ApplyMultipliersToAllies(battle);
            _skillRebindDirty = true;
            ShowToast("全队已满血复活");
        }

        private static bool ReviveHeroInPlace(Battle battle, BattleHero hero)
        {
            if (battle == null || hero == null || hero.actorInfo == null) return false;
            try
            {
                hero.Respawn();
                hero.actorInfo.deadAndHide = false;
                if (hero.actorInfo.attrib != null)
                {
                    int maxHp = hero.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_HP);
                    int maxMp = hero.actorInfo.attrib.GetAttr(AttrType.EN_ATTR_MAX_MP);
                    if (maxHp > 0) hero.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_HP, maxHp);
                    if (maxMp > 0) hero.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_MP, maxMp);
                }
                BroadcastBloodChanged(hero.actorInfo);
                RefreshAllPvePortraits();
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaPveSandbox] ReviveHeroInPlace failed: " + ex.Message);
                return false;
            }
        }

        public static void ClearCurrentWaveEnemies()
        {
            if (!IsOfflinePveOrChallenge()) return;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null || battle.RedTeam == null || battle.RedTeam.Members == null) return;

            BattleActor killer = BattleUitls.GetOwnerControlledActor();
            List<BattleActor> snapshot = new List<BattleActor>();
            List<BattleActor> redMembers = battle.RedTeam.Members;
            for (int i = 0; i < redMembers.Count; i++)
            {
                BattleActor a = redMembers[i];
                if (a == null || a.IsInvalid || a.actorInfo == null || a.actorInfo.attrib == null) continue;
                if (a.actorInfo.IsDead()) continue;
                if ((int)a.ActorType == 7) continue;
                snapshot.Add(a);
            }

            int killed = 0;
            for (int i = 0; i < snapshot.Count; i++)
            {
                BattleActor enemy = snapshot[i];
                try
                {
                    enemy.actorInfo.attrib.SetAttrBase(AttrType.EN_ATTR_HP, 0);
                    if (enemy.actorInfo.behavior != null)
                    {
                        enemy.actorInfo.behavior.SetDead();
                    }
                    enemy.OnDead(killer);
                    BroadcastBloodChanged(enemy.actorInfo);
                    killed++;
                }
                catch
                {
                }
            }

            ShowToast(killed > 0 ? ("已清空本波敌人 (" + killed + ")") : "当前无存活敌人");
        }

        // ==================== 克隆 ×3 全链路核心修复 ====================

        public static bool InterceptGamePlayPvePlayerPostInit(GamePlayPVE gp, ActorInfo actorInfo)
        {
            if (gp == null || actorInfo == null || !IsOfflinePveOrChallenge()) return false;
            if (MobaGameType.gameType != GameType.PVE) return false;

            BattlePlayer controlPlayer = BattleUitls.GetControlPlayer();
            if (controlPlayer == null || gp.PVEHeroList == null) return false;

            List<BattleActor> actorList = controlPlayer.GetActorList();
            if (actorList == null || actorList.Count == 0) return false;

            int slotIdx = -1;
            for (int k = 0; k < actorList.Count; k++)
            {
                if (actorList[k] != null && actorList[k].actorInfo == actorInfo)
                {
                    slotIdx = k;
                    break;
                }
            }
            if (slotIdx < 0)
            {
                slotIdx = controlPlayer.GetActorIndexByRoleID(actorInfo.iRole);
            }

            if (slotIdx >= 0 && slotIdx < gp.PVEHeroList.Length)
            {
                UIGamePVEHeroItem item = gp.PVEHeroList[slotIdx];
                if (item != null)
                {
                    item.Index = slotIdx;
                    item.HeroID = actorInfo.iRole;
                    if (item.PVEHeroHP != null) item.PVEHeroHP.fillAmount = 1f;
                    if (item.PVEHeroUnSelectHp != null) item.PVEHeroUnSelectHp.fillAmount = 1f;
                    item.gameObject.SetActive(true);
                }

                SyncPortraitSelectionByIndex(gp, controlPlayer);
            }

            BattleActor controlledActor = controlPlayer.GetControlledActor();
            for (int j = 0; j < actorList.Count; j++)
            {
                if (actorList[j] != null && actorList[j].actorInfo != null && actorList[j].actorInfo.headInfo != null)
                {
                    actorList[j].actorInfo.headInfo.ChangePVEBloodDisp(controlledActor == actorList[j]);
                }
            }

            _skillRebindDirty = true;
            return true;
        }

        public static void OnPostGamePlayPveHeroChange(GamePlayPVE gp, BattlePlayer player)
        {
            if (gp == null || !IsOfflinePveOrChallenge()) return;
            BattlePlayer cp = (player != null) ? player : BattleUitls.GetControlPlayer();
            if (cp != null)
            {
                SyncPortraitSelectionByIndex(gp, cp);
            }
            RebindAllPlaySkillActorInfos();
        }

        public static void OnPostMobaGamePlayDataHeroChange(MobaGamePlayData data, BattlePlayer player)
        {
            if (data == null || !IsOfflinePveOrChallenge()) return;
            BattlePlayer cp = (player != null) ? player : BattleUitls.GetControlPlayer();
            if (cp == null || data.PVEModeHeroItems == null) return;
            int activeIdx = cp.ControlRoleIndex;
            int count = data.PVEModeHeroItems.Count;
            for (int i = 0; i < count; i++)
            {
                PVEModeHeroItem item = data.PVEModeHeroItems.GetItem(i);
                if (item == null) continue;
                item.OnRefreshSelect(item.Index == activeIdx);
            }
        }

        private static void SyncPortraitSelectionByIndex(GamePlayPVE gp, BattlePlayer cp)
        {
            if (gp == null || cp == null || gp.PVEHeroList == null) return;
            int activeIdx = cp.ControlRoleIndex;
            for (int i = 0; i < gp.PVEHeroList.Length; i++)
            {
                UIGamePVEHeroItem item = gp.PVEHeroList[i];
                if (item == null || !item.gameObject.activeSelf) continue;
                item.OnRefreshSelect(i == activeIdx);
            }
        }

        private static void RefreshAllPvePortraits()
        {
            try
            {
                UnityEngine.Object[] items = UnityEngine.Object.FindObjectsOfType(typeof(UIGamePVEHeroItem));
                if (items != null)
                {
                    for (int i = 0; i < items.Length; i++)
                    {
                        UIGamePVEHeroItem item = items[i] as UIGamePVEHeroItem;
                        if (item != null && item.gameObject.activeInHierarchy)
                        {
                            item.OnRefreshHP();
                        }
                    }
                }
            }
            catch
            {
            }
        }

        public static void RebindAllPlaySkillActorInfos()
        {
            try
            {
                BattleActor controlled = BattleUitls.GetOwnerControlledActor();
                if (controlled == null || controlled.actorInfo == null) return;

                if (!_fiPlaySkillChecked)
                {
                    _fiPlaySkillChecked = true;
                    _fiPlaySkillActorInfo = typeof(PlaySkill).GetField("mActorInfo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
                if (_fiPlaySkillActorInfo == null) return;

                UnityEngine.Object[] skills = UnityEngine.Object.FindObjectsOfType(typeof(PlaySkill));
                if (skills == null) return;
                for (int i = 0; i < skills.Length; i++)
                {
                    PlaySkill ps = skills[i] as PlaySkill;
                    if (ps == null) continue;
                    _fiPlaySkillActorInfo.SetValue(ps, controlled.actorInfo);
                    ps.RefreshSkillIcon();
                }
            }
            catch
            {
            }
        }

        private static void BroadcastBloodChanged(ActorInfo info)
        {
            if (info == null) return;
            try
            {
                LanHooks.BroadcastTyped1("BloodChanged", info);
            }
            catch
            {
            }
        }

        private static void ShowToast(string msg)
        {
            try
            {
                TipsMgr.ShowTransParentTips(msg, Color.white, new Vector3(0f, 160f, 0f), 1.6f, string.Empty);
            }
            catch
            {
            }
        }

        private static void ApplyTimeScale()
        {
            if (_paused)
            {
                Time.timeScale = 0f;
            }
            else
            {
                Time.timeScale = SpeedOptions[_speedIdx];
            }
        }

        // ==================== 选人界面 [克隆×3] NGUI 快捷入口 ====================

        public static void OnPveHeroSelectUpdateTool(PVEHeroSelecetCtrl ctrl)
        {
            if (ctrl == null || !IsOfflinePveSelectScene()) return;
            _activeSelectCtrl = ctrl;
            try
            {
                Transform existing = ctrl.transform.Find("WemobaPveClone3Btn");
                if (existing != null)
                {
                    existing.gameObject.SetActive(true);
                    return;
                }

                HarvestHudFont(ctrl.gameObject);
                EnsureWhiteTex();

                GameObject btnObj = new GameObject("WemobaPveClone3Btn");
                btnObj.layer = ctrl.gameObject.layer;
                btnObj.transform.parent = ctrl.transform;
                btnObj.transform.localPosition = new Vector3(310f, 185f, 0f);
                btnObj.transform.localRotation = Quaternion.identity;
                btnObj.transform.localScale = Vector3.one;

                UITexture bg = (UITexture)btnObj.AddComponent(typeof(UITexture));
                bg.mainTexture = _whiteTex;
                bg.color = new Color(0.14f, 0.45f, 0.82f, 0.92f);
                bg.width = 116;
                bg.height = 40;
                bg.depth = 60;

                BoxCollider col = (BoxCollider)btnObj.AddComponent(typeof(BoxCollider));
                col.size = new Vector3(116f, 40f, 1f);
                col.center = Vector3.zero;

                GameObject lblObj = new GameObject("Label");
                lblObj.layer = btnObj.layer;
                lblObj.transform.parent = btnObj.transform;
                lblObj.transform.localPosition = Vector3.zero;
                lblObj.transform.localRotation = Quaternion.identity;
                lblObj.transform.localScale = Vector3.one;

                UILabel lbl = (UILabel)lblObj.AddComponent(typeof(UILabel));
                ApplyLabelFont(lbl, 20);
                lbl.text = "克隆×3";
                lbl.color = Color.white;
                lbl.depth = 61;
                lbl.width = 110;
                lbl.height = 34;

                UIEventListener.Get(btnObj).onClick = new UIEventListener.VoidDelegate(OnClone3ButtonClicked);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaPveSandbox] OnPveHeroSelectUpdateTool failed: " + ex.Message);
            }
        }

        private static void OnClone3ButtonClicked(GameObject go)
        {
            ApplyClone3Selection(_activeSelectCtrl);
        }

        private static void ApplyClone3Selection(PVEHeroSelecetCtrl ctrl)
        {
            if (ctrl == null || !IsOfflinePveSelectScene()) return;
            try
            {
                MBHeroData seed = null;

                if (ctrl.pveHeroList != null)
                {
                    for (int i = 0; i < ctrl.pveHeroList.Count; i++)
                    {
                        if (ctrl.pveHeroList[i] != null && ctrl.pveHeroList[i].heroData != null && ctrl.pveHeroList[i].heroData.heroID > 0)
                        {
                            seed = ctrl.pveHeroList[i].heroData;
                            break;
                        }
                    }
                }

                if (seed == null && ctrl.selectedHeroList != null && ctrl.selectedHeroList.Count > 0)
                {
                    seed = HeroCache.GetHeroDataByID(ctrl.selectedHeroList[0], true);
                }

                if (seed == null || seed.heroID <= 0)
                {
                    ShowToast("请先点选 1 名英雄再点击克隆×3");
                    return;
                }

                if (ctrl.selectedHeroList == null)
                {
                    ctrl.selectedHeroList = new List<int>();
                }
                ctrl.selectedHeroList.Clear();

                if (ctrl.pveHeroList != null && ctrl.pveHeroList.Count > 0)
                {
                    for (int i = 0; i < ctrl.pveHeroList.Count && i < 3; i++)
                    {
                        if (ctrl.pveHeroList[i] != null)
                        {
                            ctrl.pveHeroList[i].ShowHeroItem(seed, false);
                        }
                        ctrl.selectedHeroList.Add(seed.heroID);
                    }
                }
                else
                {
                    ctrl.selectedHeroList.Add(seed.heroID);
                    ctrl.selectedHeroList.Add(seed.heroID);
                    ctrl.selectedHeroList.Add(seed.heroID);
                }

                MethodInfo miRefresh = typeof(PVEHeroSelecetCtrl).GetMethod("UpdateFightForce", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (miRefresh != null)
                {
                    miRefresh.Invoke(ctrl, null);
                }

                ShowToast("已切换 3× 相同英雄出战");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaPveSandbox] ApplyClone3Selection failed: " + ex.Message);
            }
        }

        // ==================== NGUI 战斗内沙盒浮窗与操作面板 ====================

        private static void EnsureHudBuilt(GameObject parentGo)
        {
            if (_hudRoot != null) return;
            if (parentGo == null) return;

            HarvestHudFont(parentGo);
            EnsureWhiteTex();

            _hudRoot = new GameObject("WemobaPveSandboxHud");
            _hudRoot.layer = parentGo.layer;
            _hudRoot.transform.parent = parentGo.transform;
            _hudRoot.transform.localPosition = Vector3.zero;
            _hudRoot.transform.localRotation = Quaternion.identity;
            _hudRoot.transform.localScale = Vector3.one;

            CreateButton(_hudRoot, "ToggleDrawer", "沙盒", 195f, 322f, 84, 34,
                new Color(0.10f, 0.14f, 0.22f, 0.88f), 85);

            _drawerPanel = new GameObject("DrawerPanel");
            _drawerPanel.layer = _hudRoot.layer;
            _drawerPanel.transform.parent = _hudRoot.transform;
            _drawerPanel.transform.localPosition = new Vector3(110f, 115f, 0f);
            _drawerPanel.transform.localRotation = Quaternion.identity;
            _drawerPanel.transform.localScale = Vector3.one;

            UITexture panelBg = (UITexture)_drawerPanel.AddComponent(typeof(UITexture));
            panelBg.mainTexture = _whiteTex;
            panelBg.color = new Color(0.06f, 0.08f, 0.13f, 0.90f);
            panelBg.width = 330;
            panelBg.height = 310;
            panelBg.depth = 86;

            float colL = -78f;
            float colR = 78f;
            float row0 = 115f;
            float stepY = 56f;
            Color btnNormal = new Color(0.16f, 0.22f, 0.34f, 0.95f);
            Color btnAction = new Color(0.18f, 0.42f, 0.28f, 0.95f);
            Color btnDanger = new Color(0.52f, 0.18f, 0.18f, 0.95f);

            _lblHpMult     = CreateButton(_drawerPanel, "CycleHp",      "血量: 1x",    colL, row0 - stepY * 0, 146, 44, btnNormal, 87);
            _lblAtkMult    = CreateButton(_drawerPanel, "CycleAtk",     "攻击: 1x",    colR, row0 - stepY * 0, 146, 44, btnNormal, 87);
            _lblGod        = CreateButton(_drawerPanel, "ToggleGod",    "无敌: 关",    colL, row0 - stepY * 1, 146, 44, btnNormal, 87);
            _lblNoCd       = CreateButton(_drawerPanel, "ToggleNoCd",   "无CD满蓝: 关", colR, row0 - stepY * 1, 146, 44, btnNormal, 87);
            _lblAutoRevive = CreateButton(_drawerPanel, "CycleRevive",  "无限复活: 关", colL, row0 - stepY * 2, 146, 44, btnNormal, 87);
            CreateButton(_drawerPanel,                  "ReviveNow",    "全队复活满血", colR, row0 - stepY * 2, 146, 44, btnAction, 87);
            _lblPause      = CreateButton(_drawerPanel, "TogglePause",  "暂停: 关",    colL, row0 - stepY * 3, 146, 44, btnNormal, 87);
            _lblSpeed      = CreateButton(_drawerPanel, "CycleSpeed",   "倍速: 1x",    colR, row0 - stepY * 3, 146, 44, btnNormal, 87);
            CreateButton(_drawerPanel,                  "ClearWave",    "一键清当前波", colL, row0 - stepY * 4, 146, 44, btnDanger, 87);
            CreateButton(_drawerPanel,                  "ResetAll",     "重置沙盒",     colR, row0 - stepY * 4, 146, 44, btnNormal, 87);

            _drawerPanel.SetActive(_drawerOpen);
        }

        private static void OnSandboxHudButtonClick(GameObject go)
        {
            if (go == null || string.IsNullOrEmpty(go.name)) return;
            const string prefix = "Btn_";
            if (!go.name.StartsWith(prefix)) return;
            OnHudButtonClicked(go.name.Substring(prefix.Length));
        }

        private static void OnHudButtonClicked(string action)
        {
            if (string.IsNullOrEmpty(action)) return;
            Battle battle = BattleUitls.CurrentBattle;

            if (action == "ToggleDrawer")
            {
                _drawerOpen = !_drawerOpen;
                if (_drawerPanel != null) _drawerPanel.SetActive(_drawerOpen);
                return;
            }
            if (action == "CycleHp")
            {
                _hpMultIdx = (_hpMultIdx + 1) % HpMultOptions.Length;
                if (battle != null) ApplyMultipliersToAllies(battle);
            }
            else if (action == "CycleAtk")
            {
                _atkMultIdx = (_atkMultIdx + 1) % AtkMultOptions.Length;
                if (battle != null) ApplyMultipliersToAllies(battle);
            }
            else if (action == "ToggleGod")
            {
                _godMode = !_godMode;
                if (_godMode && battle != null) ApplyGodModeToAllies(battle);
            }
            else if (action == "ToggleNoCd")
            {
                _noCdFullMp = !_noCdFullMp;
                if (_noCdFullMp && battle != null) ApplyNoCdAndFullMpToAllies(battle);
            }
            else if (action == "CycleRevive")
            {
                _autoReviveMode = (_autoReviveMode + 1) % 3;
            }
            else if (action == "ReviveNow")
            {
                ReviveAndHealAllAllies();
            }
            else if (action == "TogglePause")
            {
                _paused = !_paused;
                ApplyTimeScale();
            }
            else if (action == "CycleSpeed")
            {
                _speedIdx = (_speedIdx + 1) % SpeedOptions.Length;
                if (!_paused) ApplyTimeScale();
            }
            else if (action == "ClearWave")
            {
                ClearCurrentWaveEnemies();
            }
            else if (action == "ResetAll")
            {
                _hpMultIdx = 0;
                _atkMultIdx = 0;
                _speedIdx = 0;
                _godMode = false;
                _noCdFullMp = false;
                _autoReviveMode = 0;
                _paused = false;
                ApplyTimeScale();
                if (battle != null) ApplyMultipliersToAllies(battle);
                ShowToast("已重置 PVE 沙盒设置");
            }

            RefreshAllButtonLabels();
        }

        private static void RefreshAllButtonLabels()
        {
            if (_lblHpMult != null) _lblHpMult.text = "血量: " + HpMultOptions[_hpMultIdx] + "x";
            if (_lblAtkMult != null) _lblAtkMult.text = "攻击: " + AtkMultOptions[_atkMultIdx] + "x";
            if (_lblGod != null) _lblGod.text = _godMode ? "无敌: 开" : "无敌: 关";
            if (_lblNoCd != null) _lblNoCd.text = _noCdFullMp ? "无CD满蓝: 开" : "无CD满蓝: 关";
            if (_lblAutoRevive != null)
            {
                string rv = (_autoReviveMode == 0) ? "关" : ((_autoReviveMode == 1) ? "1秒" : "即时");
                _lblAutoRevive.text = "无限复活: " + rv;
            }
            if (_lblPause != null) _lblPause.text = _paused ? "暂停: 开" : "暂停: 关";
            if (_lblSpeed != null) _lblSpeed.text = "倍速: " + (int)SpeedOptions[_speedIdx] + "x";
        }

        private static UILabel CreateButton(GameObject parent, string action, string text, float x, float y, int w, int h, Color bgColor, int depth)
        {
            GameObject btn = new GameObject("Btn_" + action);
            btn.layer = parent.layer;
            btn.transform.parent = parent.transform;
            btn.transform.localPosition = new Vector3(x, y, 0f);
            btn.transform.localRotation = Quaternion.identity;
            btn.transform.localScale = Vector3.one;

            UITexture tex = (UITexture)btn.AddComponent(typeof(UITexture));
            tex.mainTexture = _whiteTex;
            tex.color = bgColor;
            tex.width = w;
            tex.height = h;
            tex.depth = depth;

            BoxCollider col = (BoxCollider)btn.AddComponent(typeof(BoxCollider));
            col.size = new Vector3((float)w, (float)h, 1f);
            col.center = Vector3.zero;

            UIEventListener.Get(btn).onClick = new UIEventListener.VoidDelegate(OnSandboxHudButtonClick);

            GameObject lblObj = new GameObject("Label");
            lblObj.layer = btn.layer;
            lblObj.transform.parent = btn.transform;
            lblObj.transform.localPosition = Vector3.zero;
            lblObj.transform.localRotation = Quaternion.identity;
            lblObj.transform.localScale = Vector3.one;

            UILabel lbl = (UILabel)lblObj.AddComponent(typeof(UILabel));
            ApplyLabelFont(lbl, 18);
            lbl.text = text;
            lbl.color = Color.white;
            lbl.depth = depth + 1;
            lbl.width = w - 6;
            lbl.height = h - 4;
            return lbl;
        }

        private static void HarvestHudFont(GameObject root)
        {
            if (_cachedTtfFont != null || _cachedUiFont != null) return;
            try
            {
                Component[] labels = root.GetComponentsInChildren(typeof(UILabel), true);
                if (labels != null)
                {
                    for (int i = 0; i < labels.Length; i++)
                    {
                        UILabel l = labels[i] as UILabel;
                        if (l == null) continue;
                        if (l.trueTypeFont != null)
                        {
                            _cachedTtfFont = l.trueTypeFont;
                            return;
                        }
                        if (l.bitmapFont != null && _cachedUiFont == null)
                        {
                            _cachedUiFont = l.bitmapFont;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static void ApplyLabelFont(UILabel lbl, int fontSize)
        {
            if (_cachedTtfFont != null)
            {
                lbl.trueTypeFont = _cachedTtfFont;
            }
            else if (_cachedUiFont != null)
            {
                lbl.bitmapFont = _cachedUiFont;
            }
            lbl.fontSize = fontSize;
            lbl.overflowMethod = UILabel.Overflow.ShrinkContent;
        }

        private static void EnsureWhiteTex()
        {
            if (_whiteTex != null) return;
            _whiteTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            Color[] px = new Color[] { Color.white, Color.white, Color.white, Color.white };
            _whiteTex.SetPixels(px);
            _whiteTex.Apply();
        }

        private static void DestroyHudQuietly()
        {
            if (_hudRoot != null)
            {
                try { UnityEngine.Object.Destroy(_hudRoot); } catch { }
            }
            _hudRoot = null;
            _drawerPanel = null;
            _lblHpMult = null;
            _lblAtkMult = null;
            _lblGod = null;
            _lblNoCd = null;
            _lblAutoRevive = null;
            _lblPause = null;
            _lblSpeed = null;
        }
    }
}
