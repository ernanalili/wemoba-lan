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
        private static readonly List<MultiplierHook> _multipliers = new List<MultiplierHook>();
        private static readonly Dictionary<int, float> _deadAtRealtime = new Dictionary<int, float>();
        private static int _tickCounter = 0;
        private static bool _skillRebindDirty = false;
        private static PVEHeroSelecetCtrl _activeSelectCtrl = null;

        // ==================== NGUI 沙盒面板引用 ====================
        private static GameObject _toggleRoot;
        private static UILabel _toggleBtnLabel;
        private static GameObject _drawerRoot;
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
            ClearMultipliers();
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
            ClearMultipliers();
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

            if (_hpMultIdx > 0 || _atkMultIdx > 0 || _multipliers.Count > 0)
            {
                ApplyMultipliersToAllies(battle);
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

        private static long SafeMultTotal(long cleanSum, long curMul, int targetMult)
        {
            if (targetMult <= 1 || cleanSum <= 0) return cleanSum;

            long desiredTotal = cleanSum * targetMult;
            if (desiredTotal > 99999999L) desiredTotal = 99999999L;
            // CAttr.GetValue 先用 int 乘万分比再除以 10000，取绝对值前先扩展到 long。
            if (curMul != 0)
            {
                long safeTotal = int.MaxValue / (curMul < 0 ? -curMul : curMul);
                if (desiredTotal > safeTotal) desiredTotal = safeTotal;
            }
            return desiredTotal;
        }

        // ChangeAttrEffect 在 IncAttrMul 后立即 GetAttr 并按比例调血，等下一帧才限幅已太晚。
        // 每个离线英雄仅包装自己的属性读取，保留原公式和技能节点。增量随属性实例而非槽位存活。
        private sealed class MultiplierHook : Attr.Hook.AttrHooker
        {
            private readonly ActorAttribute _attrib;
            private readonly Attr.Hook.AttrHooker _inner;
            private int _hpMult = 1, _atkMult = 1;
            private int _hpAdd, _atkAdd, _magAdd;
            private int _lastMax;

            public MultiplierHook(ActorAttribute attrib) : base(null)
            {
                _attrib = attrib;
                _inner = attrib.AttrMgr.mHook;
                attrib.AttrMgr.mHook = this;
                _multipliers.Add(this);
            }

            private void RefreshAdd(AttrType type, int mult, ref int applied)
            {
                if (mult == 1 && applied == 0) return;
                Attr.CAttr node = _attrib.AttrMgr.GetDBAttri(type);
                long cleanSum = (long)node.mBase + node.mAddVal + node.mSubVal - applied;
                int next = (int)(SafeMultTotal(cleanSum, node.mMulVal, mult) - cleanSum);
                if (next == applied) return;
                _attrib.IncAttrAdd(type, next - applied);
                applied = next;
            }

            // SameMaxHPAttr.UnDoAdjust 用「撤销后的上限 + 施加时的 delta」还原旧上限。
            // 切档或叠加限幅后，按当前倍率重算每个存续效果移除时的差值。
            private void SyncBuffDeltas()
            {
                ActorInfo info = _attrib.mActor;
                if (info == null || info.behavior == null || info.behavior.mBuffMgr == null) return;
                List<Buff> buffs = info.behavior.lstBuff;
                if (buffs == null || buffs.Count == 0) return;
                Attr.CAttr node = _attrib.AttrMgr.GetDBAttri(AttrType.EN_ATTR_MAX_HP);
                long cleanSum = (long)node.mBase + node.mAddVal + node.mSubVal - _hpAdd;
                for (int i = 0; i < buffs.Count; i++)
                {
                    if (buffs[i] == null || buffs[i].lstEffects == null) continue;
                    List<BuffEffect> effects = buffs[i].lstEffects;
                    for (int j = 0; j < effects.Count; j++)
                    {
                        ChangeAttrEffect e = effects[j] as ChangeAttrEffect;
                        if (e == null || e.mType != AttrType.EN_ATTR_MAX_HP || !e.bIsDoBuff || e.bIsUnDoBuff ||
                            !e.resotreChangeValue || e.mSetValue != 0 || (e.bIsAimGiver ? e.giver : e.owner) != info) continue;
                        long mul = (long)node.mMulVal - e.mMulValue;
                        long sum = SafeMultTotal(cleanSum - e.mAddValue - e.mSubValue, mul, _hpMult);
                        long without = sum + sum * mul / 10000L;
                        if (without < 1) without = 1;
                        if (without > 99999999L) without = 99999999L;
                        e.mSameMaxHpAttr.delta = _lastMax - (int)without;
                    }
                }
            }

            private int RefreshMaxHp(int mult)
            {
                int oldMax = _lastMax;
                bool switched = _hpMult != mult;
                _hpMult = mult;
                RefreshAdd(AttrType.EN_ATTR_MAX_HP, mult, ref _hpAdd);
                _lastMax = _inner.GetAttr(AttrType.EN_ATTR_MAX_HP);
                if (switched || (mult > 1 && oldMax != _lastMax)) SyncBuffDeltas();
                return _lastMax;
            }

            public override int GetAttr(AttrType type)
            {
                if (type == AttrType.EN_ATTR_MAX_HP) return RefreshMaxHp(_hpMult);
                if (type == AttrType.EN_ATTR_ATK) RefreshAdd(type, _atkMult, ref _atkAdd);
                if (type == AttrType.EN_ATTR_MAGIC) RefreshAdd(type, _atkMult, ref _magAdd);
                return _inner.GetAttr(type);
            }

            public void Apply(int hpMult, int atkMult)
            {
                _atkMult = atkMult;
                RefreshAdd(AttrType.EN_ATTR_ATK, atkMult, ref _atkAdd);
                RefreshAdd(AttrType.EN_ATTR_MAGIC, atkMult, ref _magAdd);
                if (_hpMult == 1 && hpMult == 1) return;

                // 技能读过新上限时已自行调血，不能二次缩放。未读时沿用上次安全值。
                int oldMax = _hpMult == 1 ? _inner.GetAttr(AttrType.EN_ATTR_MAX_HP) : _lastMax;
                int newMax = RefreshMaxHp(hpMult);
                ActorInfo info = _attrib.mActor;
                if (oldMax == newMax || oldMax <= 0 || newMax <= 0 || info == null || info.IsDead()) return;
                int cur = _attrib.GetAttr(AttrType.EN_ATTR_HP);
                long scaled = ((long)cur * newMax + oldMax / 2) / oldMax;
                _attrib.SetAttrBase(AttrType.EN_ATTR_HP, scaled < 1 ? 1 : scaled > newMax ? newMax : (int)scaled);
                BroadcastBloodChanged(info);
            }

            public void Restore()
            {
                _multipliers.Remove(this);
                if (_attrib.AttrMgr == null || _attrib.AttrMgr.mHook != this) return;
                Apply(1, 1);
                _attrib.AttrMgr.mHook = _inner;
            }

            public override void AddNode(Attr.Hook.HookNode node) { _inner.AddNode(node); }
            public override void DelNode(Attr.Hook.HookNode node) { _inner.DelNode(node); }

            public override void OnDeInit()
            {
                // CAttrMgr 在这里已经释放了属性表。
                _multipliers.Remove(this);
                _inner.OnDeInit();
            }
        }

        private static void ClearMultipliers()
        {
            while (_multipliers.Count > 0) _multipliers[_multipliers.Count - 1].Restore();
        }

        private static void ApplyMultipliersToAllies(Battle battle)
        {
            if (WemobaLanSession.IsOnlineGame) return;
            int hpMult = HpMultOptions[_hpMultIdx];
            int atkMult = AtkMultOptions[_atkMultIdx];
            if (hpMult == 1 && atkMult == 1)
            {
                ClearMultipliers();
                return;
            }
            if (battle == null || battle.BlueTeam == null || battle.BlueTeam.Members == null) return;
            List<BattleActor> members = battle.BlueTeam.Members;
            for (int i = 0; i < members.Count; i++)
            {
                BattleActor a = members[i];
                if (a == null || !a.IsHero() || a.actorInfo == null) continue;
                ActorAttribute attrib = a.actorInfo.attrib;
                if (attrib == null || attrib.AttrMgr == null || attrib.AttrMgr.mHook == null) continue;
                MultiplierHook hook = attrib.AttrMgr.mHook as MultiplierHook;
                if (hook == null) hook = new MultiplierHook(attrib);
                hook.Apply(hpMult, atkMult);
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
                // ActorType 7 = BattleSpring (fountain, unkillable); ActorType 5=Tower, 6=Base are killable
                if ((int)a.ActorType == (int)BattleActorType.BattleActorTypeSpring) continue;
                // Skip permanent invincible rocket launcher hazards (8119)
                if (a.roleID == 8119) continue;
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

            bool settledOrUnblocked = WemobaSingleplayerCampaign.ForceUnblockPveSandboxClear(battle, killed);
            if (settledOrUnblocked)
            {
                ShowToast(killed > 0 ? ("已清空本波并触发通关结算 (" + killed + ")") : "已解除卡关并触发通关结算");
            }
            else
            {
                ShowToast(killed > 0 ? ("已清空本波敌人 (" + killed + ")") : "当前无存活敌人（再点一次强制结算）");
            }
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
                Transform existing = ctrl.transform.Find("WemobaPveClone3Root");
                if (existing != null)
                {
                    existing.gameObject.SetActive(true);
                    return;
                }

                HarvestHudFont(ctrl.gameObject);
                EnsureWhiteTex();

                int uiLayer = ctrl.gameObject.layer;
                GameObject rootObj = new GameObject("WemobaPveClone3Root");
                rootObj.layer = uiLayer;
                rootObj.transform.parent = ctrl.transform;
                rootObj.transform.localPosition = new Vector3(310f, 185f, 0f);
                rootObj.transform.localRotation = Quaternion.identity;
                rootObj.transform.localScale = Vector3.one;

                // 独立 UIPanel (depth=20)：高于选人界面 Left_logic(3/4) 与 Buttom_logic(2)，低于进战场遮罩 mask(30)
                UIPanel clonePanel = rootObj.AddComponent(typeof(UIPanel)) as UIPanel;
                if (clonePanel != null)
                {
                    clonePanel.depth = 20;
                }

                CreateFlatButton(
                    rootObj, "WemobaPveClone3Btn", 0f, 0f, 116, 40,
                    new Color(0.14f, 0.45f, 0.82f, 0.94f),
                    new Color(0.84f, 0.67f, 0.28f, 0.92f),
                    "克隆×3", 20, 10, uiLayer,
                    new UIEventListener.VoidDelegate(OnClone3ButtonClicked));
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
            if (parentGo == null) return;
            if (_toggleRoot != null && _drawerRoot != null) return;

            HarvestHudFont(parentGo);
            EnsureWhiteTex();

            int uiLayer = parentGo.layer;
            Color borderGold = new Color(0.84f, 0.67f, 0.28f, 0.90f);
            Color borderSlate = new Color(0.32f, 0.45f, 0.62f, 0.85f);
            Color btnNormal = new Color(0.14f, 0.20f, 0.31f, 0.95f);
            Color btnAction = new Color(0.16f, 0.38f, 0.25f, 0.95f);
            Color btnDanger = new Color(0.48f, 0.16f, 0.17f, 0.95f);

            // 1. 顶部入口按钮：独立 UIPanel(depth=590) + UIAnchor(Side.Top, pixelOffset=(230, -34))
            // 避开左上 PVEInfo/HDInfo/ChallengeScore (X<=-196)、正中 PVETargetHead/HeroTargetHead (X:[-123,+178])、右上 BigSkillButton/PVETeamInfo (X>=+301)
            if (_toggleRoot == null)
            {
                _toggleRoot = new GameObject("__WemobaPveSandboxToggleRoot__");
                _toggleRoot.layer = uiLayer;
                _toggleRoot.transform.parent = parentGo.transform;
                _toggleRoot.transform.localPosition = Vector3.zero;
                _toggleRoot.transform.localRotation = Quaternion.identity;
                _toggleRoot.transform.localScale = Vector3.one;

                UIPanel togglePanel = _toggleRoot.AddComponent(typeof(UIPanel)) as UIPanel;
                if (togglePanel != null)
                {
                    togglePanel.depth = 590;
                }

                UIAnchor anchor = _toggleRoot.AddComponent(typeof(UIAnchor)) as UIAnchor;
                if (anchor != null)
                {
                    anchor.side = UIAnchor.Side.Top;
                    anchor.pixelOffset = new Vector2(230f, -34f);
                    anchor.runOnlyOnce = false;
                }

                _toggleBtnLabel = CreateFlatButton(
                    _toggleRoot, "Btn_ToggleDrawer", 0f, 0f, 96, 38,
                    new Color(0.10f, 0.16f, 0.24f, 0.92f), borderGold,
                    _drawerOpen ? "收起沙盒" : "沙盒", 18, 10, uiLayer,
                    new UIEventListener.VoidDelegate(OnSandboxHudButtonClick));
            }

            // 2. 居中展开面板：独立 UIPanel(depth=600) + Backdrop BoxCollider 吸收穿透点击 + [×] 关闭按钮
            if (_drawerRoot == null)
            {
                _drawerRoot = new GameObject("__WemobaPveSandboxDrawer__");
                _drawerRoot.layer = uiLayer;
                _drawerRoot.transform.parent = parentGo.transform;
                _drawerRoot.transform.localPosition = new Vector3(0f, 16f, 0f);
                _drawerRoot.transform.localRotation = Quaternion.identity;
                _drawerRoot.transform.localScale = Vector3.one;

                UIPanel drawerPanel = _drawerRoot.AddComponent(typeof(UIPanel)) as UIPanel;
                if (drawerPanel != null)
                {
                    drawerPanel.depth = 600;
                }

                const int panelW = 368;
                const int panelH = 344;

                CreateSolidRect(_drawerRoot, "OuterBorder", 0f, 0f, panelW + 4, panelH + 4, borderGold, 1, uiLayer);
                UITexture bg = CreateSolidRect(_drawerRoot, "Backdrop", 0f, 0f, panelW, panelH, new Color(0.05f, 0.08f, 0.13f, 0.92f), 2, uiLayer);
                if (bg != null)
                {
                    BoxCollider blockClick = bg.gameObject.AddComponent(typeof(BoxCollider)) as BoxCollider;
                    if (blockClick != null)
                    {
                        blockClick.size = new Vector3((float)panelW, (float)panelH, 2f);
                        blockClick.center = Vector3.zero;
                    }
                }

                // 顶栏标题 + [×] 关闭按钮
                CreateSolidRect(_drawerRoot, "HeaderBar", 0f, 152f, panelW, 38, new Color(0.10f, 0.15f, 0.23f, 0.96f), 4, uiLayer);
                CreateHudLabel(_drawerRoot, "LblTitle", -18f, 152f, 290, 30, 18, "[fbc932]PVE 沙盒控制台[-]", Color.white, 6, uiLayer);
                CreateFlatButton(
                    _drawerRoot, "Btn_CloseDrawer", 160f, 152f, 36, 28,
                    new Color(0.45f, 0.14f, 0.16f, 0.95f), borderGold,
                    "×", 20, 8, uiLayer,
                    new UIEventListener.VoidDelegate(OnSandboxHudButtonClick));

                float colL = -88f;
                float colR = 88f;
                float row0 = 96f;
                float stepY = 56f;
                UIEventListener.VoidDelegate clickCb = new UIEventListener.VoidDelegate(OnSandboxHudButtonClick);

                _lblHpMult     = CreateFlatButton(_drawerRoot, "Btn_CycleHp",     colL, row0 - stepY * 0, 162, 44, btnNormal, borderSlate, "血量: 1x",    18, 10, uiLayer, clickCb);
                _lblAtkMult    = CreateFlatButton(_drawerRoot, "Btn_CycleAtk",    colR, row0 - stepY * 0, 162, 44, btnNormal, borderSlate, "攻击: 1x",    18, 10, uiLayer, clickCb);
                _lblGod        = CreateFlatButton(_drawerRoot, "Btn_ToggleGod",   colL, row0 - stepY * 1, 162, 44, btnNormal, borderSlate, "无敌: 关",    18, 10, uiLayer, clickCb);
                _lblNoCd       = CreateFlatButton(_drawerRoot, "Btn_ToggleNoCd",  colR, row0 - stepY * 1, 162, 44, btnNormal, borderSlate, "无CD满蓝: 关", 18, 10, uiLayer, clickCb);
                _lblAutoRevive = CreateFlatButton(_drawerRoot, "Btn_CycleRevive", colL, row0 - stepY * 2, 162, 44, btnNormal, borderSlate, "无限复活: 关", 18, 10, uiLayer, clickCb);
                CreateFlatButton(_drawerRoot,                  "Btn_ReviveNow",   colR, row0 - stepY * 2, 162, 44, btnAction, borderGold,  "全队复活满血", 18, 10, uiLayer, clickCb);
                _lblPause      = CreateFlatButton(_drawerRoot, "Btn_TogglePause", colL, row0 - stepY * 3, 162, 44, btnNormal, borderSlate, "暂停: 关",    18, 10, uiLayer, clickCb);
                _lblSpeed      = CreateFlatButton(_drawerRoot, "Btn_CycleSpeed",  colR, row0 - stepY * 3, 162, 44, btnNormal, borderSlate, "倍速: 1x",    18, 10, uiLayer, clickCb);
                CreateFlatButton(_drawerRoot,                  "Btn_ClearWave",   colL, row0 - stepY * 4, 162, 44, btnDanger, borderSlate, "一键清当前波", 18, 10, uiLayer, clickCb);
                CreateFlatButton(_drawerRoot,                  "Btn_ResetAll",    colR, row0 - stepY * 4, 162, 44, btnNormal, borderSlate, "重置沙盒",    18, 10, uiLayer, clickCb);

                _drawerRoot.SetActive(_drawerOpen);
            }
        }

        private static void SetDrawerOpen(bool open)
        {
            _drawerOpen = open;
            if (_drawerRoot != null)
            {
                _drawerRoot.SetActive(_drawerOpen);
            }
            if (_toggleBtnLabel != null)
            {
                _toggleBtnLabel.text = _drawerOpen ? "收起沙盒" : "沙盒";
            }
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
                SetDrawerOpen(!_drawerOpen);
                return;
            }
            if (action == "CloseDrawer")
            {
                SetDrawerOpen(false);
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
                ClearMultipliers();
                ShowToast("已重置 PVE 沙盒设置");
            }

            RefreshAllButtonLabels();
        }

        private static void RefreshAllButtonLabels()
        {
            if (_toggleBtnLabel != null) _toggleBtnLabel.text = _drawerOpen ? "收起沙盒" : "沙盒";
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

        private static UITexture CreateSolidRect(GameObject parent, string name, float x, float y, int width, int height, Color color, int depth, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UITexture tex = go.AddComponent(typeof(UITexture)) as UITexture;
            if (tex != null)
            {
                tex.mainTexture = _whiteTex;
                tex.shader = Shader.Find("Unlit/Transparent Colored");
                tex.width = width;
                tex.height = height;
                tex.color = color;
                tex.depth = depth;
            }
            return tex;
        }

        private static UILabel CreateHudLabel(GameObject parent, string name, float x, float y, int width, int height, int fontSize, string text, Color color, int depth, int layer)
        {
            GameObject go = new GameObject(name);
            go.layer = layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            UILabel lbl = go.AddComponent(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                ApplyLabelFont(lbl, fontSize);
                lbl.width = width;
                lbl.height = height;
                lbl.color = color;
                lbl.text = text;
                lbl.alignment = NGUIText.Alignment.Center;
                lbl.effectStyle = UILabel.Effect.Outline;
                lbl.effectColor = new Color(0f, 0f, 0f, 0.85f);
                lbl.effectDistance = new Vector2(1f, 1f);
                lbl.depth = depth;
            }
            return lbl;
        }

        private static UILabel CreateFlatButton(GameObject parent, string name, float x, float y, int width, int height, Color bgColor, Color borderColor, string text, int fontSize, int baseDepth, int layer, UIEventListener.VoidDelegate onClick)
        {
            GameObject btnGo = new GameObject(name);
            btnGo.layer = layer;
            btnGo.transform.parent = parent.transform;
            btnGo.transform.localPosition = new Vector3(x, y, 0f);
            btnGo.transform.localRotation = Quaternion.identity;
            btnGo.transform.localScale = Vector3.one;

            CreateSolidRect(btnGo, "Border", 0f, 0f, width + 2, height + 2, borderColor, baseDepth, layer);
            CreateSolidRect(btnGo, "Bg", 0f, 0f, width, height, bgColor, baseDepth + 1, layer);

            BoxCollider bc = btnGo.AddComponent(typeof(BoxCollider)) as BoxCollider;
            if (bc != null)
            {
                bc.size = new Vector3((float)width, (float)height, 2f);
                bc.center = Vector3.zero;
            }

            UIEventListener ev = UIEventListener.Get(btnGo);
            if (ev != null)
            {
                ev.onClick = onClick;
            }

            return CreateHudLabel(btnGo, "Label", 0f, 0f, width - 8, height - 4, fontSize, text, Color.white, baseDepth + 2, layer);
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
                        if (l.bitmapFont != null)
                        {
                            if (l.bitmapFont.isDynamic && l.bitmapFont.dynamicFont != null)
                            {
                                _cachedTtfFont = l.bitmapFont.dynamicFont;
                                return;
                            }
                            if (_cachedUiFont == null)
                            {
                                _cachedUiFont = l.bitmapFont;
                            }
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
            _whiteTex.Apply(false, false);
            _whiteTex.hideFlags = HideFlags.HideAndDontSave;
        }

        private static void DestroyHudQuietly()
        {
            if (_toggleRoot != null)
            {
                try { UnityEngine.Object.Destroy(_toggleRoot); } catch { }
            }
            if (_drawerRoot != null)
            {
                try { UnityEngine.Object.Destroy(_drawerRoot); } catch { }
            }
            _toggleRoot = null;
            _toggleBtnLabel = null;
            _drawerRoot = null;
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
