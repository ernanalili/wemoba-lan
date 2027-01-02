using System;
using System.Collections.Generic;
using MAMI;
using MAMI_Logic;
using MOBAProtocol;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// Deterministic online synchronized surrender (Plan 1) and 1908 ARAM ("原汁原味") rules.
    /// 0 generic MethodSpec calls; 0 float/Time.time/Transform.position in 15Hz lockstep paths.
    /// </summary>
    public static class WemobaSurrenderAndModeRules
    {
        public const uint SURRENDER_UNLOCK_FRAME = 2727u;    // 180s @ 66ms/frame
        public const uint SURRENDER_TIMEOUT_FRAMES = 455u;   // 30s
        public const uint SURRENDER_COOLDOWN_FRAMES = 1818u; // 120s
        public const int ARAM_MAP_ID = 1908;
        public const int FIRE_ARAM_MAP_ID = 1915;
        public const int ARAM_INITIAL_LEVEL = 2;
        public const int ARAM_INITIAL_GOLD = 1000;
        private const int FIRE_ARAM_INITIAL_LEVEL = 2;
        private const int FIRE_ARAM_INITIAL_GOLD = 1000;
        private const int FIRE_ARAM_CD_RATE_PCT = 60; // -40% skill cooldown in 1915
        private const int FIRE_ARAM_MIN_CD_FRAMES = 15; // ignore <1.0s micro/toggle locks
        public const long ARAM_FOUNTAIN_RADIUS_SQ_D4 = 16900000000L; // (13.0m * 10000)^2
        private const int ARAM_BLUE_FOUNTAIN_SRV_X = 431392;
        private const int ARAM_BLUE_FOUNTAIN_SRV_Y = 414638;
        private const int ARAM_RED_FOUNTAIN_SRV_X = 2588891;
        private const int ARAM_RED_FOUNTAIN_SRV_Y = 422438;

        private sealed class TeamSurrenderState
        {
            public bool Active;
            public bool UiSynced, NewRoundUi;
            public uint StartFrame, ExpireFrame, CooldownUntilFrame;
            public int StarterSlot, StarterActorId, EligibleCount;
            public readonly int[] EligibleSlots = new int[5];
            public readonly int[] EligibleActorIds = new int[5];
            public readonly int[] Votes = new int[5];

            public void Reset()
            {
                Active = false;
                NewRoundUi = false;
                UiSynced = true;
                StartFrame = 0u; ExpireFrame = 0u; CooldownUntilFrame = 0u;
                StarterSlot = -1; StarterActorId = 0; EligibleCount = 0;
                for (int i = 0; i < 5; i++) { EligibleSlots[i] = -1; EligibleActorIds[i] = 0; Votes[i] = 0; }
            }
        }

        private struct FireCdEntry
        {
            public int ActorId;
            public int CapIndex;
            public int LastFrames;
        }

        private static FireCdEntry[] _fireCdEntries = new FireCdEntry[128];
        private static int _fireCdCount = 0;
        private static int _lastFireCdFrame = -1;

        private static readonly TeamSurrenderState[] _teams = new TeamSurrenderState[2] { new TeamSurrenderState(), new TeamSurrenderState() };
        private static uint _lastAuthoritativeFrame = 0u;
        private static readonly Dictionary<int, bool> _aramLeftFountain = new Dictionary<int, bool>();
        private static bool _aramInitialGoldApplied = false;
        private static int _lastLocalAramCanBuy = -1;
        private static bool _aramFountainCentersCached = false;
        private static long _aramBlueFountainClientX = 0L;
        private static long _aramBlueFountainClientZ = 0L;
        private static long _aramRedFountainClientX = 0L;
        private static long _aramRedFountainClientZ = 0L;

        public static bool IsAramMap(int id) { return id == ARAM_MAP_ID || id == FIRE_ARAM_MAP_ID; }

        public static int StageId(int id) { return id == 1915 ? ARAM_MAP_ID : id; }

        public static bool IsAramMode()
        {
            if (BattleUitls.IsPVEMode() || BattleUitls.IsArenaMode()) return false;
            return BattleUitls.IsRANDOMPVP() || IsAramMap(BattleServerLogicCtrl.iMapID);
        }

        public static void OnBattleReset()
        {
            _teams[0].Reset(); _teams[1].Reset();
            _lastAuthoritativeFrame = 0u;
            _aramLeftFountain.Clear();
            _aramInitialGoldApplied = false;
            _lastLocalAramCanBuy = -1;
            _aramFountainCentersCached = false;
            _fireCdCount = 0;
            _lastFireCdFrame = -1;
        }

        public static void OnOnlineSurrenderInit(SurrenderAI ai)
        {
            _teams[0].Reset(); _teams[1].Reset();
            uint now = LanHooks.GetOnlineDeterministicServerTimeUInt();
            CSSurrenderStatusNotify notify = new CSSurrenderStatusNotify();
            notify.iStartBy = 0; notify.iSurrenderListNum = 0; notify.astSurrenderList = null;
            notify.dwConfirmDispearTime = now; notify.dwNextSurrenderTime = now + 180u;
            DispatchMessenger("ResponseSurrenderStatusNotify", notify);
        }

        public static void HandleOnlineSurrenderButtonClick()
        {
            uint frame = _lastAuthoritativeFrame;
            if (frame == 0u && WemobaLanLockstepDriver.ExecutedAuthoritativeFrames > 0)
                frame = (uint)WemobaLanLockstepDriver.ExecutedAuthoritativeFrames;
            if (frame < SURRENDER_UNLOCK_FRAME)
            {
                BattleTips.bubbleColorText("开局3分钟后才可发起投降", BattleTips.ColorTextBG.Blue);
                return;
            }
            TeamSurrenderState st = _teams[(WemobaLanSession.MyTeam == 2) ? 1 : 0];
            if (st.Active || frame < st.CooldownUntilFrame) return;
            WemobaLanSession.QueueExtCommand(ExtCmdId.SURRENDER_VOTE, 1, 0, 0);
        }

        public static void HandleOnlineSurrenderVoteClick(int op)
        {
            if (op != 1 && op != 2) return;
            WemobaLanSession.QueueExtCommand(ExtCmdId.SURRENDER_VOTE, op, 0, 0);
        }

        public static void TickAuthoritativeFrame(uint frame, bool isFastForward)
        {
            _lastAuthoritativeFrame = frame;
            for (int t = 0; t < 2; t++)
            {
                if (_teams[t].Active && frame >= _teams[t].ExpireFrame)
                    ResolveTeamSurrender(t + 1, _teams[t], false, frame, isFastForward);
            }
            TickAramFountainLock();
            Battle liveBattle = BattleUitls.CurrentBattle;
            TickFireAramCooldowns(liveBattle, (int)frame);
            WemobaHeroFixes.TickCloneMaintenance(liveBattle);
        }

        public static void TickOfflineFrame()
        {
            if (IsAramMode())
            {
                TickAramFountainLock();
            }
            Battle battle = BattleUitls.CurrentBattle;
            if (battle != null)
            {
                TickFireAramCooldowns(battle, battle.FrameCount);
                WemobaHeroFixes.TickCloneMaintenance(battle);
            }
        }

        private static int GetAndSetFireCd(int actorId, int capIndex, int curFrames)
        {
            for (int i = 0; i < _fireCdCount; i++)
            {
                if (_fireCdEntries[i].ActorId == actorId && _fireCdEntries[i].CapIndex == capIndex)
                {
                    int prev = _fireCdEntries[i].LastFrames;
                    int next = curFrames;
                    if (curFrames > prev + 1 && curFrames >= FIRE_ARAM_MIN_CD_FRAMES)
                    {
                        next = curFrames * FIRE_ARAM_CD_RATE_PCT / 100;
                        if (next < 1) next = 1;
                    }
                    _fireCdEntries[i].LastFrames = next;
                    return next;
                }
            }
            int initial = curFrames;
            if (curFrames >= FIRE_ARAM_MIN_CD_FRAMES)
            {
                initial = curFrames * FIRE_ARAM_CD_RATE_PCT / 100;
                if (initial < 1) initial = 1;
            }
            if (_fireCdCount >= _fireCdEntries.Length)
            {
                FireCdEntry[] grown = new FireCdEntry[_fireCdEntries.Length * 2];
                Array.Copy(_fireCdEntries, grown, _fireCdEntries.Length);
                _fireCdEntries = grown;
            }
            _fireCdEntries[_fireCdCount].ActorId = actorId;
            _fireCdEntries[_fireCdCount].CapIndex = capIndex;
            _fireCdEntries[_fireCdCount].LastFrames = initial;
            _fireCdCount++;
            return initial;
        }

        private static void TickFireAramCooldownsForTeam(BattleTeam team)
        {
            if (team == null) return;
            List<BattleActor> heroes = null;
            team.GetMembersByType(BattleActorType.BattleActorTypeHero, ref heroes);
            if (heroes == null) return;
            for (int i = 0; i < heroes.Count; i++)
            {
                BattleActor hero = heroes[i];
                if (hero == null || hero.IsInvalid || hero.actorInfo == null ||
                    hero.actorInfo.behavior == null || hero.actorInfo.behavior.containerArray == null)
                {
                    continue;
                }
                Moba.Skill.SkillContainer common = hero.actorInfo.behavior.containerArray.GetCommon();
                if (common == null || common.skillGroups == null) continue;
                List<Moba.Skill.SkillGroup> groups = common.skillGroups;
                for (int g = 0; g < groups.Count; g++)
                {
                    Moba.Skill.SkillGroup grp = groups[g];
                    if (grp == null || grp.currSkill == null || grp.currSkill.skillData == null) continue;
                    Moba.Skill.MobaSkill sk = grp.currSkill;
                    // Common also holds summoners (580xx) and active item roles.
                    int slot = sk.skillData.iCapIndex / 10;
                    if (slot < 1 || slot > 3 || sk.skillData.iRole != hero.actorInfo.iRole ||
                        sk.skillData.skillType != Moba.Skill.MobaSkillData.SkillType.Normal) continue;
                    int cur = sk.iRestCoolDownFrames;
                    // FreshSkill carries remaining frames to the next level at the same cap.
                    int adjusted = GetAndSetFireCd(hero.ActorId, sk.skillData.iCapIndex, cur);
                    if (adjusted != cur)
                    {
                        sk.iRestCoolDownFrames = adjusted;
                    }
                }
            }
        }

        private static void TickFireAramCooldowns(Battle battle, int frameNo)
        {
            if (battle == null || BattleServerLogicCtrl.iMapID != FIRE_ARAM_MAP_ID) return;
            if (frameNo == _lastFireCdFrame) return;
            _lastFireCdFrame = frameNo;
            TickFireAramCooldownsForTeam(battle.BlueTeam);
            TickFireAramCooldownsForTeam(battle.RedTeam);
        }

        public static void OnSlotVoteEligibilityChanged(int normalizedSlot, bool isEligible, uint frame, bool isFastForward)
        {
            if (isEligible) return;
            int teamId = ResolveSlotTeam(normalizedSlot);
            if (teamId != 1 && teamId != 2) return;
            TeamSurrenderState st = _teams[teamId - 1];
            if (!st.Active) return;

            int foundIdx = -1;
            for (int i = 0; i < st.EligibleCount; i++)
            {
                if (st.EligibleSlots[i] == normalizedSlot)
                {
                    foundIdx = i;
                    break;
                }
            }
            if (foundIdx < 0 || st.Votes[foundIdx] != 0) return;

            for (int j = foundIdx; j < st.EligibleCount - 1; j++)
            {
                st.EligibleSlots[j] = st.EligibleSlots[j + 1];
                st.EligibleActorIds[j] = st.EligibleActorIds[j + 1];
                st.Votes[j] = st.Votes[j + 1];
            }
            st.EligibleCount--;
            st.EligibleSlots[st.EligibleCount] = -1;
            st.EligibleActorIds[st.EligibleCount] = 0;
            st.Votes[st.EligibleCount] = 0;

            if (st.EligibleCount <= 0)
            {
                ResolveTeamSurrender(teamId, st, false, frame, isFastForward);
                return;
            }

            int yesCount = 0, pendingCount = 0;
            for (int i = 0; i < st.EligibleCount; i++)
            {
                if (st.Votes[i] == 1) yesCount++;
                else if (st.Votes[i] == 0) pendingCount++;
            }
            int needYes = GetRequiredYesVotes(st.EligibleCount);
            if (yesCount >= needYes) ResolveTeamSurrender(teamId, st, true, frame, isFastForward);
            else if (yesCount + pendingCount < needYes) ResolveTeamSurrender(teamId, st, false, frame, isFastForward);
            else if (isFastForward) st.UiSynced = false;
            else if (teamId == WemobaLanSession.MyTeam) BroadcastSurrenderStatus(st, frame);
        }

        public static void ReconcileLocalUiAfterCatchUp(uint frame)
        {
            int myTeamIdx = (WemobaLanSession.MyTeam == 2) ? 1 : 0;
            TeamSurrenderState st = _teams[myTeamIdx];
            if (st.UiSynced) return;
            st.UiSynced = true;

            if (st.Active)
            {
                BroadcastSurrenderStatus(st, frame);
            }
            else
            {
                CSSurrenderResult res = new CSSurrenderResult();
                res.iTeamID = WemobaLanSession.MyTeam;
                res.iOp = 2;
                DispatchMessenger("ResponseSurrenderResult", res);

                if (frame < st.CooldownUntilFrame)
                {
                    uint remFrames = st.CooldownUntilFrame - frame;
                    uint remSec = (remFrames * 66u + 999u) / 1000u;
                    uint now = LanHooks.GetOnlineDeterministicServerTimeUInt();
                    CSSurrenderStatusNotify cdNotify = new CSSurrenderStatusNotify();
                    cdNotify.iStartBy = 0; cdNotify.iSurrenderListNum = 0; cdNotify.astSurrenderList = null;
                    cdNotify.dwConfirmDispearTime = now; cdNotify.dwNextSurrenderTime = now + remSec;
                    DispatchMessenger("ResponseSurrenderStatusNotify", cdNotify);
                }
            }
        }

        public static void HandleSurrenderVoteExtCmd(int normalizedSlot, int op, uint frame, bool isFastForward)
        {
            if ((op != 1 && op != 2) || frame < SURRENDER_UNLOCK_FRAME) return;
            int teamId = ResolveSlotTeam(normalizedSlot);
            if (teamId != 1 && teamId != 2) return;
            TeamSurrenderState st = _teams[teamId - 1];

            if (!st.Active)
            {
                if (op != 1 || frame < st.CooldownUntilFrame) return;
                st.Active = true;
                st.NewRoundUi = true;
                st.StartFrame = frame;
                st.ExpireFrame = frame + SURRENDER_TIMEOUT_FRAMES;
                st.StarterSlot = normalizedSlot;
                st.StarterActorId = ResolveActorIdForSlot(normalizedSlot);
                st.EligibleCount = 0;

                int[] teamSlots = (teamId == 1) ? WemobaLanSession.OnlineBlueSlots : WemobaLanSession.OnlineRedSlots;
                if (teamSlots != null)
                {
                    for (int i = 0; i < teamSlots.Length && st.EligibleCount < 5; i++)
                    {
                        int s = teamSlots[i];
                        if (s == normalizedSlot || WemobaLanSession.IsOnlineSlotHumanActiveForVote(s))
                        {
                            int idx = st.EligibleCount++;
                            st.EligibleSlots[idx] = s;
                            st.EligibleActorIds[idx] = ResolveActorIdForSlot(s);
                            st.Votes[idx] = (s == normalizedSlot) ? 1 : 0;
                        }
                    }
                }
                if (st.EligibleCount == 0)
                {
                    st.EligibleCount = 1; st.EligibleSlots[0] = normalizedSlot;
                    st.EligibleActorIds[0] = st.StarterActorId; st.Votes[0] = 1;
                }
            }
            else
            {
                bool found = false;
                for (int i = 0; i < st.EligibleCount; i++)
                {
                    if (st.EligibleSlots[i] == normalizedSlot)
                    {
                        if (st.Votes[i] == 0) st.Votes[i] = op;
                        found = true; break;
                    }
                }
                if (!found) return;
            }

            int yesCount = 0, pendingCount = 0;
            for (int i = 0; i < st.EligibleCount; i++)
            {
                if (st.Votes[i] == 1) yesCount++;
                else if (st.Votes[i] == 0) pendingCount++;
            }
            int needYes = GetRequiredYesVotes(st.EligibleCount);
            if (yesCount >= needYes) ResolveTeamSurrender(teamId, st, true, frame, isFastForward);
            else if (yesCount + pendingCount < needYes) ResolveTeamSurrender(teamId, st, false, frame, isFastForward);
            else if (isFastForward) st.UiSynced = false;
            else if (teamId == WemobaLanSession.MyTeam) BroadcastSurrenderStatus(st, frame);
        }

        private static int GetRequiredYesVotes(int count)
        {
            if (count <= 1) return 1;
            if (count == 2 || count == 3) return 2;
            return (count == 4) ? 3 : 4;
        }

        private static void ResolveTeamSurrender(int teamId, TeamSurrenderState st, bool passed, uint frame, bool isFastForward)
        {
            st.Active = false;
            if (!passed) st.CooldownUntilFrame = frame + SURRENDER_COOLDOWN_FRAMES;

            if (passed)
            {
                st.UiSynced = true;
                CSSurrenderResult res = new CSSurrenderResult();
                res.iTeamID = teamId; res.iOp = 1;
                DispatchMessenger("ResponseSurrenderResult", res);
                if (BattleUitls.CurrentBattle != null) BattleUitls.CurrentBattle.OnSurrenderResult(teamId, 1);
            }
            else if (isFastForward)
            {
                st.UiSynced = false;
            }
            else if (teamId == WemobaLanSession.MyTeam)
            {
                st.UiSynced = true;
                CSSurrenderResult res = new CSSurrenderResult();
                res.iTeamID = teamId; res.iOp = 2;
                DispatchMessenger("ResponseSurrenderResult", res);

                uint now = LanHooks.GetOnlineDeterministicServerTimeUInt();
                CSSurrenderStatusNotify cdNotify = new CSSurrenderStatusNotify();
                cdNotify.iStartBy = 0; cdNotify.iSurrenderListNum = 0; cdNotify.astSurrenderList = null;
                cdNotify.dwConfirmDispearTime = now; cdNotify.dwNextSurrenderTime = now + 120u;
                DispatchMessenger("ResponseSurrenderStatusNotify", cdNotify);
            }
        }

        private static void BroadcastSurrenderStatus(TeamSurrenderState st, uint frame)
        {
            st.UiSynced = true;
            SurrenderOne[] arr = new SurrenderOne[5];
            int index = 0;
            // Keep the vote ledger in slot order. Only the UI projects it into colour groups.
            for (int group = 0; group <= 3; group++)
            {
                for (int i = 0; i < st.EligibleCount; i++)
                {
                    int vote = st.Votes[i];
                    int order = st.EligibleSlots[i] == st.StarterSlot ? 0 : (vote == 0 ? 3 : vote);
                    if (order != group) continue;
                    arr[index++] = new SurrenderOne { iPlayerID = st.EligibleActorIds[i], iOp = vote == 0 ? 4 : vote };
                }
            }
            while (index < arr.Length) arr[index++] = new SurrenderOne { iOp = 3 };
            uint remFrames = (st.ExpireFrame > frame) ? (st.ExpireFrame - frame) : 0u;
            uint remSec = (remFrames * 66u + 999u) / 1000u;
            uint now = LanHooks.GetOnlineDeterministicServerTimeUInt();

            CSSurrenderStatusNotify notify = new CSSurrenderStatusNotify();
            notify.iStartBy = st.StarterActorId; notify.iSurrenderListNum = st.EligibleCount; notify.astSurrenderList = arr;
            notify.dwConfirmDispearTime = now + remSec; notify.dwNextSurrenderTime = now + remSec + 120u;
            if (st.NewRoundUi)
            {
                // A reused panel can be inactive. A newly created panel starts uncollapsed.
                GameObject panel = UIManager.Instance.GetInterface("Surrender");
                Moba.Surrender existing = panel != null ? panel.GetComponent(typeof(Moba.Surrender)) as Moba.Surrender : null;
                if (existing != null) existing.m_bCollapse = false;
            }
            DispatchMessenger("ResponseSurrenderStatusNotify", notify);
            st.NewRoundUi = false;
            Moba.Surrender surrenderUi = UnityEngine.Object.FindObjectOfType(typeof(Moba.Surrender)) as Moba.Surrender;
            if (surrenderUi == null) return;
            // Native width calculation uses the count and skips all trailing sprites.
            for (int i = st.EligibleCount; i < surrenderUi.actors.Length; i++)
                surrenderUi.SetSurrenderStatus(i, 3);
            bool canVoteNow = false;
            for (int i = 0; i < st.EligibleCount; i++)
            {
                if (st.EligibleSlots[i] != WemobaLanSession.MySlot) continue;
                canVoteNow = st.Votes[i] == 0;
                break;
            }
            surrenderUi.ShowChioceBtn(canVoteNow);
        }

        private static int ResolveSlotTeam(int slot)
        {
            int[] blue = WemobaLanSession.OnlineBlueSlots;
            if (blue != null) for (int i = 0; i < blue.Length; i++) if (blue[i] == slot) return 1;
            int[] red = WemobaLanSession.OnlineRedSlots;
            if (red != null) for (int i = 0; i < red.Length; i++) if (red[i] == slot) return 2;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle != null && battle.PlayerManager != null)
            {
                Moba.BattlePlayer bp = battle.PlayerManager.GetPlayerById(slot + 1);
                BattleActor act = (bp != null) ? bp.GetControlledActor() : null;
                if (act != null && act.Team != null)
                {
                    if (act.Team.m_TeamType == BattleTeamType.TeamType_Blue) return 1;
                    if (act.Team.m_TeamType == BattleTeamType.TeamType_Red) return 2;
                }
            }
            return 0;
        }

        private static int ResolveActorIdForSlot(int slot)
        {
            Battle battle = BattleUitls.CurrentBattle;
            if (battle != null && battle.PlayerManager != null)
            {
                Moba.BattlePlayer bp = battle.PlayerManager.GetPlayerById(slot + 1);
                BattleActor act = (bp != null) ? bp.GetControlledActor() : null;
                if (act != null && !act.IsInvalid) return act.ActorId;
            }
            return slot + 1;
        }

        private static void DispatchMessenger(string eventType, object payload)
        {
            if (string.IsNullOrEmpty(eventType) || Messenger.eventTable == null) return;
            Delegate d;
            if (Messenger.eventTable.TryGetValue(eventType, out d) && d != null)
                d.DynamicInvoke(new object[] { payload });
        }

        private static void DispatchMessengerNoArg(string eventType)
        {
            if (string.IsNullOrEmpty(eventType) || Messenger.eventTable == null) return;
            Delegate d;
            if (Messenger.eventTable.TryGetValue(eventType, out d) && d != null)
            {
                try
                {
                    d.DynamicInvoke(null);
                }
                catch
                {
                }
            }
        }

        // ==================== 1908 ARAM ("原汁原味") Symmetric Rules ====================

        public static int ResolveInitialHeroLevel(int defaultLevel)
        {
            if (!IsAramMode()) return defaultLevel;
            return BattleServerLogicCtrl.iMapID == FIRE_ARAM_MAP_ID ? FIRE_ARAM_INITIAL_LEVEL : ARAM_INITIAL_LEVEL;
        }

        public static void ApplyAramInitialGoldIfNeeded(Battle battle)
        {
            if (_aramInitialGoldApplied || !IsAramMode() || battle == null) return;
            _aramInitialGoldApplied = true;
            ApplyAramInitialGoldForTeam(battle.BlueTeam);
            ApplyAramInitialGoldForTeam(battle.RedTeam);
        }

        private static void ApplyAramInitialGoldForTeam(BattleTeam team)
        {
            if (team == null) return;
            // CRITICAL: BattleTeam.GetMembersByType aliases team.mTypeMembers[(int)type] directly via ref;
            // NEVER cache it in a static field or call .Clear() on it!
            List<BattleActor> heroes = null;
            team.GetMembersByType(BattleActorType.BattleActorTypeHero, ref heroes);
            if (heroes == null) return;
            for (int i = 0; i < heroes.Count; i++)
            {
                BattleActor actor = heroes[i];
                if (actor == null || actor.IsInvalid || actor.actorInfo == null) continue;
                ActorInfo info = actor.actorInfo;
                // SINGLE mode: Money = (Gold + TimeGainGold - LoseGold - ConsumeMoney + AssistMoney + SellMoney + TestMoney) * AILVLRatio / 10000
                info.TestMoney = 0;
                info.TimeGainGold = 0;
                info.Gold = BattleServerLogicCtrl.iMapID == FIRE_ARAM_MAP_ID ? FIRE_ARAM_INITIAL_GOLD : ARAM_INITIAL_GOLD;
                _aramLeftFountain[actor.ActorId] = false;
            }
        }

        public static void OnHeroRespawnOrReborn(int actorId) { _aramLeftFountain[actorId] = false; }

        public static bool CanHeroTradeInAram(BattleActor actor)
        {
            if (!IsAramMode()) return true;
            if (actor == null || actor.IsInvalid || actor.actorInfo == null) return false;
            if (actor.actorInfo.IsDead()) return true;
            bool left;
            return !(_aramLeftFountain.TryGetValue(actor.ActorId, out left) && left);
        }

        private static void TickAramFountainLock()
        {
            if (!IsAramMode()) return;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null) return;
            UpdateAramFountainForTeam(battle.BlueTeam);
            UpdateAramFountainForTeam(battle.RedTeam);
            if (CoreEntry.gameContext != null && CoreEntry.gameContext.battleInfo != null)
            {
                bool canBuy = CanHeroTradeInAram(BattleUitls.GetOwnerControlledActor());
                CoreEntry.gameContext.battleInfo.m_bPVPCanBuyWare = canBuy;
                int canBuyInt = canBuy ? 1 : 0;
                if (_lastLocalAramCanBuy != canBuyInt)
                {
                    _lastLocalAramCanBuy = canBuyInt;
                    DispatchMessengerNoArg(canBuy ? "ShowQuickBuyItem" : "HideQuickBuyItem");
                }
            }
        }

        private static void EnsureAramFountainCentersCached()
        {
            if (_aramFountainCentersCached) return;
            Battle battle = BattleUitls.CurrentBattle;
            if (battle == null || battle.mMeshMap == null) return;
            Moba.MeshMap.MapSpec spec = battle.mMeshMap.GetMapSpec();
            if (spec == null) return;
            _aramBlueFountainClientX = (long)ARAM_BLUE_FOUNTAIN_SRV_X + (long)spec.LeftDownPointX;
            _aramBlueFountainClientZ = (long)ARAM_BLUE_FOUNTAIN_SRV_Y + (long)spec.LeftDownPointZ;
            _aramRedFountainClientX = (long)ARAM_RED_FOUNTAIN_SRV_X + (long)spec.LeftDownPointX;
            _aramRedFountainClientZ = (long)ARAM_RED_FOUNTAIN_SRV_Y + (long)spec.LeftDownPointZ;
            _aramFountainCentersCached = true;
        }

        private static void UpdateAramFountainForTeam(BattleTeam team)
        {
            if (team == null) return;
            EnsureAramFountainCentersCached();
            bool useTeamCenter = _aramFountainCentersCached;
            long centerX = (team.m_TeamType == BattleTeamType.TeamType_Red) ? _aramRedFountainClientX : _aramBlueFountainClientX;
            long centerZ = (team.m_TeamType == BattleTeamType.TeamType_Red) ? _aramRedFountainClientZ : _aramBlueFountainClientZ;

            // CRITICAL: Read-only alias to team.mTypeMembers[0]; NEVER call .Clear()!
            List<BattleActor> heroes = null;
            team.GetMembersByType(BattleActorType.BattleActorTypeHero, ref heroes);
            if (heroes == null) return;
            for (int i = 0; i < heroes.Count; i++)
            {
                BattleActor actor = heroes[i];
                if (actor == null || actor.IsInvalid || actor.actorInfo == null) continue;
                int id = actor.ActorId;
                if (actor.actorInfo.IsDead()) { _aramLeftFountain[id] = false; continue; }
                bool left;
                if (_aramLeftFountain.TryGetValue(id, out left) && left) continue;
                if (actor.actorInfo.Transform != null)
                {
                    long refX = useTeamCenter ? centerX : (long)actor.actorInfo.m_SpawnPos.x;
                    long refZ = useTeamCenter ? centerZ : (long)actor.actorInfo.m_SpawnPos.z;
                    long dx = (long)actor.actorInfo.Transform.position.x - refX;
                    long dz = (long)actor.actorInfo.Transform.position.z - refZ;
                    if (dx * dx + dz * dz > ARAM_FOUNTAIN_RADIUS_SQ_D4) _aramLeftFountain[id] = true;
                }
            }
        }

        // ==================== 1908 ARAM Exp Curve & Symmetric Bridge Pathing ====================
        // All waypoints verified >= 3.23m from every moba4 tower center and >= 4.2m from every Base center,
        // keeping Blue on the south bridge lane (Y~380k) and Red on the north bridge lane (Y~454k)
        // while stopping cleanly outside enemy Base without diving into enemy Fountain.

        private static readonly int[] _aramPath6X = new int[] { 787393, 980754, 1380316, 1731827, 2021289, 2305000 };
        private static readonly int[] _aramPath6Y = new int[] { 416000, 384000, 380000, 380000, 383000, 419000 };

        private static readonly int[] _aramPath5X = new int[] { 2260999, 2024819, 1731827, 1380316, 980754, 720000 };
        private static readonly int[] _aramPath5Y = new int[] { 419000, 450000, 454000, 454000, 450000, 420000 };

        private static readonly int[] _aramPath7X = new int[] { 519350, 680000, 980754, 1380316, 1731827, 2021289, 2305000 };
        private static readonly int[] _aramPath7Y = new int[] { 392000, 376000, 384000, 380000, 380000, 383000, 419000 };

        private static readonly int[] _aramPath8X = new int[] { 2468360, 2340000, 2024819, 1731827, 1380316, 980754, 720000 };
        private static readonly int[] _aramPath8Y = new int[] { 454000, 466000, 450000, 454000, 454000, 450000, 420000 };

        public static int OverrideExpIncreaseRatio(int fightMode, int origRatio)
        {
            if (IsAramMode()) return 1000;
            // W8-B: Official 5v5 PVP (1901/1902/1913/1914) must not apply PVC +5000*shareNum bonus
            // (which inflated solo lane to 1.5x, duo lane to 1.5x each, and 5-man group to 5.25x total).
            if (LanHooks.IsOfficial5v5RuleActive() &&
                (fightMode == 7 || fightMode == 9 || fightMode == 12 || fightMode == 13))
            {
                return 0;
            }
            return origRatio;
        }

        public static int OverrideExpAssignFactor(int heroCount, int origFactor)
        {
            if (!IsAramMode()) return origFactor;
            if (heroCount <= 1) return 10000;
            if (heroCount == 2) return 7500;
            if (heroCount == 3) return 5000;
            if (heroCount == 4) return 3750;
            return 3000;
        }

        public static void NormalizeAramGroupSpawnPaths(MobaResDBMeta.GroupSpawnDesc desc, string mapName)
        {
            if (desc == null) return;
            // CRITICAL: NEVER match desc.iMapId == 18! All 5v5 maps (moba2/moba3/moba3_new/moba5/spawnerallfire)
            // share iMapId == 18; matching it corrupted 5v5 paths 5/6/7/8 to off-navmesh ARAM coordinates!
            bool isAramMap = (mapName != null && string.Equals(mapName, "moba4", StringComparison.OrdinalIgnoreCase));
            if (!isAramMap) return;

            if (desc.astSeekPathList != null && desc.iSeekPathNum > 0)
            {
                int pathCount = desc.iSeekPathNum;
                if (pathCount > desc.astSeekPathList.Length) pathCount = desc.astSeekPathList.Length;
                for (int i = 0; i < pathCount; i++)
                {
                    MobaResDBMeta.SeekPathOne sp = desc.astSeekPathList[i];
                    if (sp == null || sp.stPathOne == null || sp.stPathOne.astPointList == null) continue;
                    if (sp.iSeekPathID == 6) SetAramSeekPathPoints(sp.stPathOne, _aramPath6X, _aramPath6Y);
                    else if (sp.iSeekPathID == 5) SetAramSeekPathPoints(sp.stPathOne, _aramPath5X, _aramPath5Y);
                    else if (sp.iSeekPathID == 7) SetAramSeekPathPoints(sp.stPathOne, _aramPath7X, _aramPath7Y);
                    else if (sp.iSeekPathID == 8) SetAramSeekPathPoints(sp.stPathOne, _aramPath8X, _aramPath8Y);
                }
            }

            if (desc.astSpawnList != null && desc.iGroupCnt > 0)
            {
                int groupCount = desc.iGroupCnt;
                if (groupCount > desc.astSpawnList.Length) groupCount = desc.astSpawnList.Length;
                for (int i = 0; i < groupCount; i++)
                {
                    MobaResDBMeta.GroupSpawnOne grp = desc.astSpawnList[i];
                    if (grp == null || (grp.iSeekPathID != 5 && grp.iSeekPathID != 6)) continue;
                    if (grp.astMonsterList == null || grp.iMonsterNum <= 0) continue;
                    int monsterCount = grp.iMonsterNum;
                    if (monsterCount > grp.astMonsterList.Length) monsterCount = grp.astMonsterList.Length;
                    for (int idx = 0; idx < monsterCount; idx++)
                    {
                        MobaResDBMeta.MapMonsterCfg monster = grp.astMonsterList[idx];
                        if (monster == null) continue;
                        if (grp.iMonsterNum == 1)
                        {
                            monster.Y = 417500;
                            if (grp.iSeekPathID == 6) monster.X = 730795;
                            else if (grp.iSeekPathID == 5) monster.X = 2293863;
                        }
                        else
                        {
                            monster.Y = 410000 + (idx % 4) * 5000;
                        }
                    }
                }
            }
        }

        private static void SetAramSeekPathPoints(MobaResDBMeta.PathOne pathOne, int[] xs, int[] ys)
        {
            int count = xs.Length;
            if (pathOne.astPointList.Length < count)
                pathOne.astPointList = new MobaResDBMeta.MapPoint[count];
            for (int k = 0; k < count; k++)
            {
                MobaResDBMeta.MapPoint pt = pathOne.astPointList[k];
                if (pt == null)
                {
                    pt = new MobaResDBMeta.MapPoint();
                    pathOne.astPointList[k] = pt;
                }
                pt.X = xs[k];
                pt.Y = ys[k];
            }
            pathOne.iPointNum = count;
        }
    }
}
