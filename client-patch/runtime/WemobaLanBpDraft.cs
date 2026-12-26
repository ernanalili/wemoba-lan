using System;
using System.Collections.Generic;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 无限火力（1913）联机开房间 BP 征召模式客户端控制器。
    /// 严格遵守 Unity 4.6.7p3 / Mono 2.0 热更铁律：
    /// - 零 MonoBehaviour 子类、零 OnGUI、零泛型 MethodSpec、零 Delegate.op_Equality、零 WemobaPatcher.cs 改动。
    /// </summary>
    internal static class WemobaLanBpDraft
    {
        private const string BpToggleBtnName = "WemobaLanBpToggleBtn";
        private const string ExtraBanPrefix = "__WemobaBpBan_";
        private const string SwapBtnName = "__WemobaBpSwapBtn__";

        private static long _serverOffsetMs = 0L;
        private static bool _hasServerOffset = false;
        private static int _localBpHoverHeroId = 0;
        private static int _lastSyncedSelfAdjustHeroId = 0;
        private static float _nextCountdownTick = 0f;
        private static string _lastSwapOfferNoticeKey = "";

        private static readonly Dictionary<int, bool> _bpGrayedIconIds = new Dictionary<int, bool>();
        private static readonly Dictionary<int, bool> _bpBannedIconIds = new Dictionary<int, bool>();
        private static readonly Dictionary<int, GameObject> _swapBtnBySlot = new Dictionary<int, GameObject>();

        private static readonly UIEventListener.VoidDelegate _toggleClickDel = new UIEventListener.VoidDelegate(OnBpToggleClicked);
        private static readonly UIEventListener.VoidDelegate _swapClickDel = new UIEventListener.VoidDelegate(OnSwapBtnClicked);

        internal static bool IsActiveBpRoom(RoomSnapshotData snap)
        {
            return snap != null && snap.State == "BP_DRAFT" && snap.Bp != null;
        }

        internal static void ResetSessionState()
        {
            _localBpHoverHeroId = 0;
            _lastSyncedSelfAdjustHeroId = 0;
            _lastSwapOfferNoticeKey = "";
            _bpGrayedIconIds.Clear();
            _bpBannedIconIds.Clear();
            _swapBtnBySlot.Clear();
        }

        // ==================== Lobby Room Panel: BP Toggle Button ====================

        internal static void RefreshRoomPanelBpToggle(PVPTeamPanelCtrl panel, RoomSnapshotData snap, int mapId, bool isHost)
        {
            if (panel == null || panel.acvBtn == null || panel.acvBtn.transform == null || panel.acvBtn.transform.parent == null)
            {
                return;
            }
            Transform parent = panel.acvBtn.transform.parent;
            Transform existing = parent.Find(BpToggleBtnName);
            GameObject btnGo = (existing != null) ? existing.gameObject : null;

            bool show = (snap != null && mapId == 1913 && (isHost || snap.DraftMode));
            if (!show)
            {
                if (btnGo != null && btnGo.activeSelf)
                {
                    btnGo.SetActive(false);
                }
                return;
            }

            if (btnGo == null)
            {
                btnGo = NGUITools.AddChild(parent.gameObject, panel.acvBtn);
                if (btnGo == null) return;
                btnGo.name = BpToggleBtnName;
                btnGo.transform.localRotation = Quaternion.identity;
                btnGo.transform.localScale = panel.acvBtn.transform.localScale;

                UIButton ub = btnGo.GetComponent(typeof(UIButton)) as UIButton;
                if (ub != null && ub.onClick != null) ub.onClick.Clear();
            }

            Vector3 acvPos = panel.acvBtn.transform.localPosition;
            btnGo.transform.localPosition = new Vector3(acvPos.x, acvPos.y + 58f, acvPos.z);
            if (!btnGo.activeSelf) btnGo.SetActive(true);

            Collider col = btnGo.GetComponent(typeof(Collider)) as Collider;
            if (col != null) col.enabled = true;

            UIEventListener ev = UIEventListener.Get(btnGo);
            if (ev != null) ev.onClick = _toggleClickDel;

            UILabel lbl = btnGo.GetComponentInChildren(typeof(UILabel)) as UILabel;
            if (lbl != null)
            {
                lbl.text = isHost
                    ? (snap.DraftMode ? "征召BP:开" : "征召BP:关")
                    : "征召BP:已开启";
                lbl.color = snap.DraftMode ? new Color(1.0f, 0.88f, 0.35f, 1.0f) : Color.white;
            }
        }

        private static void OnBpToggleClicked(GameObject go)
        {
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (snap == null || snap.State != "LOBBY") return;
            if (!WemobaLanSession.IsHost())
            {
                WemobaLanNativeRoomUI.ShowToast("仅房主可切换无限火力征召BP模式");
                return;
            }
            bool next = !snap.DraftMode;
            WemobaLanSession.RequestBpToggleDraft(next);
            WemobaLanNativeRoomUI.ShowToast(next ? "已开启无限火力 BP 征召模式（每队2Ban + 蛇形选人）" : "已切换为无限火力标准自选模式");
        }

        // ==================== Hero Select Panel: Full BP Sync ====================

        internal static void SyncServerClock(BpStateViewData bp)
        {
            if (bp == null || bp.ServerTimeMs <= 0L) return;
            _serverOffsetMs = bp.ServerTimeMs - LanProtocol.NowUnixMs();
            _hasServerOffset = true;
        }

        private static int GetRemainingTurnSeconds(BpStateViewData bp)
        {
            if (bp == null || bp.TurnDeadlineMs <= 0L) return 0;
            long nowServer = LanProtocol.NowUnixMs() + (_hasServerOffset ? _serverOffsetMs : 0L);
            long remMs = bp.TurnDeadlineMs - nowServer;
            if (remMs <= 0L) return 0;
            return (int)((remMs + 999L) / 1000L);
        }

        internal static bool IsHeroGloballyPicked(RoomSnapshotData snap, BpStateViewData bp, int heroId)
        {
            if (snap == null || bp == null || heroId <= 0 || snap.Players == null) return false;
            for (int i = 0; i < snap.Players.Count; i++)
            {
                RoomPlayerView p = snap.Players[i];
                if (p != null && p.HeroId == heroId && bp.IsSlotLocked(p.Slot))
                {
                    return true;
                }
            }
            return false;
        }

        internal static int ResolveSideHeadDisplayHero(RoomSnapshotData snap, RoomPlayerView pv, bool isMySide, out bool isHoverOnly)
        {
            isHoverOnly = false;
            if (pv == null) return 0;
            if (pv.HeroId > 0 && WemobaLanDetRandom.IsValidPlayableHero(pv.HeroId))
            {
                return pv.HeroId;
            }
            if (isMySide && IsActiveBpRoom(snap))
            {
                int hover = snap.Bp.GetHoverForSlot(pv.Slot);
                if (hover > 0 && WemobaLanDetRandom.IsValidPlayableHero(hover))
                {
                    isHoverOnly = true;
                    return hover;
                }
            }
            return 0;
        }

        internal static void RefreshHeroSelectBp(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap)
        {
            if (ctrl == null || !IsActiveBpRoom(snap))
            {
                HideBpExtras(ctrl);
                return;
            }

            BpStateViewData bp = snap.Bp;
            SyncServerClock(bp);

            int mySlot = WemobaLanSession.MySlot;
            bool isHost = WemobaLanSession.IsHost();
            bool isMyTurn = bp.IsSlotActive(mySlot) && !bp.IsSlotLocked(mySlot);

            // 1. Update countdown & stage titles
            UpdateCountdownLabel(ctrl, bp);
            UpdateStageBannerAndButton(ctrl, snap, bp, mySlot, isHost, isMyTurn);

            // 2. Render Ban Info bar (myBanCtrl + enBanCtrl + extra cloned slots for 2v2/3v3 bans)
            RenderBanBar(ctrl, bp);

            // 3. Sync hero icon grid: native SetBan for banned heroes, gray out globally picked heroes
            SyncBpHeroGrid(ctrl, snap, bp);

            // 4. In ADJUST phase, ensure local 3D model reflects final/swapped hero & render swap buttons
            if (bp.Stage == "ADJUST")
            {
                SyncLocalModelInAdjust(ctrl, snap, mySlot);
                RenderSwapButtons(ctrl, snap, bp, mySlot);
            }
            else
            {
                HideSwapButtons();
                _lastSyncedSelfAdjustHeroId = 0;
            }
        }

        internal static void TickCountdown(PVPHeroSelectCtrl ctrl)
        {
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (ctrl == null || !IsActiveBpRoom(snap)) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextCountdownTick) return;
            _nextCountdownTick = now + 0.25f;
            UpdateCountdownLabel(ctrl, snap.Bp);
        }

        private static void UpdateCountdownLabel(PVPHeroSelectCtrl ctrl, BpStateViewData bp)
        {
            if (ctrl == null || ctrl.timeTxt == null || bp == null) return;
            int sec = GetRemainingTurnSeconds(bp);
            ctrl.timeTxt.text = sec.ToString();
        }

        private static void UpdateStageBannerAndButton(
            PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, BpStateViewData bp,
            int mySlot, bool isHost, bool isMyTurn)
        {
            string stageTitle;
            string stageSub;
            string btnText;

            if (bp.Stage == "BAN")
            {
                string teamText = (bp.ActiveTeam == 1) ? "蓝方" : "红方";
                if (isMyTurn)
                {
                    stageTitle = "【BP禁用回合】轮到你禁用英雄";
                    stageSub = (_localBpHoverHeroId > 0)
                        ? ("已选中禁用：" + GetHeroShortName(_localBpHoverHeroId) + "，点右下角确认禁用")
                        : "请点击列表选择要禁用的英雄（不选直接点确认=空Ban）";
                    btnText = (_localBpHoverHeroId > 0) ? "确认禁用" : "空Ban跳过";
                }
                else
                {
                    stageTitle = "【BP禁用阶段】" + teamText + "禁用中...";
                    stageSub = "等待" + teamText + "1楼禁用英雄（双方各禁 " + bp.BansPerTeam + " 名）";
                    btnText = "等待禁用";
                }
            }
            else if (bp.Stage == "PICK")
            {
                string teamText = (bp.ActiveTeam == 1) ? "蓝方" : "红方";
                if (isMyTurn)
                {
                    stageTitle = "【BP选人回合】轮到你锁定英雄！";
                    stageSub = "全球唯一不可重复，请选定英雄并点击右下角锁定";
                    btnText = "锁定英雄";
                }
                else if (bp.IsSlotLocked(mySlot))
                {
                    stageTitle = "【BP选人阶段】" + teamText + "选人中...";
                    stageSub = "你已锁定出战英雄，可趁间隙调整皮肤与召唤师技能";
                    btnText = "已锁定";
                }
                else
                {
                    stageTitle = "【BP选人阶段】" + teamText + "选人中...";
                    stageSub = "可先点英雄向队友展示【预选】，轮到你的回合再锁定";
                    btnText = "预选等待中";
                }
            }
            else
            {
                stageTitle = "【最终调整阶段】换英雄 / 换皮肤 / 选技能";
                stageSub = "点左侧队友头像旁的「换」可交换英雄，倒计时结束自动开战";
                btnText = isHost ? "立即开战" : "等待开战";
            }

            if (ctrl.nameTxt != null) ctrl.nameTxt.text = stageTitle;
            if (ctrl.nameTxt2 != null) ctrl.nameTxt2.text = stageSub;
            if (ctrl.startBtn != null)
            {
                UILabel lbl = ctrl.startBtn.GetComponentInChildren(typeof(UILabel)) as UILabel;
                if (lbl != null) lbl.text = btnText;
            }
        }

        private static void RenderBanBar(PVPHeroSelectCtrl ctrl, BpStateViewData bp)
        {
            if (ctrl == null || ctrl.BanInfo == null || bp == null) return;
            if (!ctrl.BanInfo.activeSelf) ctrl.BanInfo.SetActive(true);

            bool myTeamIsBlue = (WemobaLanSession.MyTeam == 1);
            List<int> myBans = myTeamIsBlue ? bp.BlueBans : bp.RedBans;
            List<int> enBans = myTeamIsBlue ? bp.RedBans : bp.BlueBans;
            int slotsPerSide = (bp.BansPerTeam > 0) ? bp.BansPerTeam : 2;

            UpdateBanSideSlots(ctrl.myBanCtrl, myBans, slotsPerSide, "My", -54f);
            UpdateBanSideSlots(ctrl.enBanCtrl, enBans, slotsPerSide, "En", +54f);
        }

        private static void UpdateBanSideSlots(HeroHeadCtrl primary, List<int> banIds, int count, string sideTag, float offsetStepX)
        {
            if (primary == null || primary.gameObject == null || primary.transform == null || primary.transform.parent == null)
            {
                return;
            }
            Transform parent = primary.transform.parent;
            Vector3 basePos = primary.transform.localPosition;

            for (int i = 0; i < count; i++)
            {
                HeroHeadCtrl slotCtrl = primary;
                if (i > 0)
                {
                    string cloneName = ExtraBanPrefix + sideTag + "_" + i;
                    Transform ex = parent.Find(cloneName);
                    GameObject go = (ex != null) ? ex.gameObject : null;
                    if (go == null)
                    {
                        go = NGUITools.AddChild(parent.gameObject, primary.gameObject);
                        if (go == null) continue;
                        go.name = cloneName;
                        go.transform.localRotation = primary.transform.localRotation;
                        go.transform.localScale = primary.transform.localScale;
                    }
                    go.transform.localPosition = new Vector3(basePos.x + offsetStepX * (float)i, basePos.y, basePos.z);
                    if (!go.activeSelf) go.SetActive(true);
                    slotCtrl = go.GetComponent(typeof(HeroHeadCtrl)) as HeroHeadCtrl;
                }
                else
                {
                    if (!primary.gameObject.activeSelf) primary.gameObject.SetActive(true);
                }

                if (slotCtrl == null) continue;
                int hid = (banIds != null && i < banIds.Count) ? banIds[i] : 0;
                ApplyBanPortrait(slotCtrl, hid);
            }

            // Hide any surplus cloned slots if bansPerTeam decreased
            for (int i = count; i < 4; i++)
            {
                Transform ex = parent.Find(ExtraBanPrefix + sideTag + "_" + i);
                if (ex != null && ex.gameObject.activeSelf) ex.gameObject.SetActive(false);
            }
        }

        private static void ApplyBanPortrait(HeroHeadCtrl head, int heroId)
        {
            if (head == null) return;
            try
            {
                if (heroId > 0)
                {
                    MBHeroData hd = HeroCache.GetHeroDataByID(heroId, false);
                    if (hd == null) hd = MBHeroData.CreateHeroDataById(heroId);
                    if (hd != null)
                    {
                        head.UpdateHead(hd, false);
                        return;
                    }
                }
                UITexture tex = head.GetComponentInChildren(typeof(UITexture)) as UITexture;
                if (tex != null) tex.mainTexture = null;
            }
            catch
            {
            }
        }

        private static void SyncBpHeroGrid(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, BpStateViewData bp)
        {
            if (ctrl == null || ctrl.heroList == null) return;
            for (int i = 0; i < ctrl.heroList.Count; i++)
            {
                PVPHeroIconCtrl ic = ctrl.heroList[i];
                if (ic == null || ic.heroID <= 0) continue;
                int key = ic.GetInstanceID();

                bool banned = bp.IsHeroBanned(ic.heroID);
                bool picked = !banned && IsHeroGloballyPicked(snap, bp, ic.heroID);

                try
                {
                    if (banned)
                    {
                        ic.SetBan(true);
                        _bpBannedIconIds[key] = true;
                        _bpGrayedIconIds.Remove(key);
                    }
                    else
                    {
                        if (_bpBannedIconIds.Remove(key))
                        {
                            ic.SetBan(false);
                        }
                        if (picked)
                        {
                            ic.BeOtherSelected(true);
                            if (ic.icon != null && ic.icon.gameObject != null)
                            {
                                PauseEffect.MakeGray(ic.icon.gameObject, true);
                                ic.icon.alpha = 0.50f;
                            }
                            _bpGrayedIconIds[key] = true;
                        }
                        else if (_bpGrayedIconIds.Remove(key))
                        {
                            ic.BeOtherSelected(false);
                            if (ic.icon != null && ic.icon.gameObject != null)
                            {
                                PauseEffect.MakeGray(ic.icon.gameObject, false);
                                ic.icon.alpha = 1.0f;
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private static void SyncLocalModelInAdjust(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, int mySlot)
        {
            if (ctrl == null || ctrl.heroModel == null || snap == null || snap.Players == null) return;
            RoomPlayerView me = null;
            for (int i = 0; i < snap.Players.Count; i++)
            {
                if (snap.Players[i] != null && snap.Players[i].Slot == mySlot)
                {
                    me = snap.Players[i];
                    break;
                }
            }
            if (me == null || me.HeroId <= 0) return;
            if (me.HeroId == _lastSyncedSelfAdjustHeroId && ctrl.heroModel.heroId == me.HeroId) return;
            _lastSyncedSelfAdjustHeroId = me.HeroId;

            if (ctrl.heroList != null)
            {
                for (int i = 0; i < ctrl.heroList.Count; i++)
                {
                    PVPHeroIconCtrl ic = ctrl.heroList[i];
                    if (ic != null && ic.heroID == me.HeroId && ic.gameObject != null)
                    {
                        try { ctrl.SelectHeroFuc(ic.gameObject); } catch { }
                        break;
                    }
                }
            }
        }

        private static void RenderSwapButtons(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, BpStateViewData bp, int mySlot)
        {
            if (ctrl == null || ctrl.myTeam == null || ctrl.startBtn == null) return;
            int teamSize = (snap.Mode == "1v1") ? 1 : ((snap.Mode == "3v3") ? 3 : 5);
            int myTeam = (WemobaLanSession.MyTeam == 1) ? 1 : 2;
            _swapBtnBySlot.Clear();

            for (int idx = 0; idx < ctrl.myTeam.Length; idx++)
            {
                PVPHeroHeadCtrl head = ctrl.myTeam[idx];
                if (head == null || head.gameObject == null || head.transform == null) continue;
                Transform ex = head.transform.Find(SwapBtnName);

                int serverSlot = (myTeam == 1) ? idx : (teamSize + idx);
                bool show = (idx < teamSize && serverSlot != mySlot && head.HeroID > 0);
                if (!show)
                {
                    if (ex != null && ex.gameObject.activeSelf) ex.gameObject.SetActive(false);
                    continue;
                }

                GameObject btnGo = (ex != null) ? ex.gameObject : null;
                if (btnGo == null)
                {
                    btnGo = NGUITools.AddChild(head.gameObject, ctrl.startBtn);
                    if (btnGo == null) continue;
                    btnGo.name = SwapBtnName;
                    btnGo.transform.localRotation = Quaternion.identity;
                    btnGo.transform.localScale = new Vector3(0.45f, 0.50f, 1.0f);
                    btnGo.transform.localPosition = new Vector3(62f, 0f, 0f);
                    UIButton ub = btnGo.GetComponent(typeof(UIButton)) as UIButton;
                    if (ub != null && ub.onClick != null) ub.onClick.Clear();
                }

                btnGo.SetActive(true);
                _swapBtnBySlot[serverSlot] = btnGo;
                UIEventListener ev = UIEventListener.Get(btnGo);
                if (ev != null) ev.onClick = _swapClickDel;

                bool incomingOffer = false;
                bool outgoingOffer = false;
                for (int o = 0; o < bp.SwapOffers.Count; o++)
                {
                    BpSwapOfferData off = bp.SwapOffers[o];
                    if (off.FromSlot == serverSlot && off.ToSlot == mySlot) incomingOffer = true;
                    if (off.FromSlot == mySlot && off.ToSlot == serverSlot) outgoingOffer = true;
                }

                UILabel lbl = btnGo.GetComponentInChildren(typeof(UILabel)) as UILabel;
                if (lbl != null)
                {
                    lbl.text = incomingOffer ? "同意换" : (outgoingOffer ? "已发换" : "换");
                    lbl.color = incomingOffer ? new Color(0.45f, 1.0f, 0.45f, 1.0f) : Color.white;
                }

                if (incomingOffer)
                {
                    string noticeKey = serverSlot + "_" + head.HeroID;
                    if (_lastSwapOfferNoticeKey != noticeKey)
                    {
                        _lastSwapOfferNoticeKey = noticeKey;
                        WemobaLanNativeRoomUI.ShowToast("队友请求与你交换「" + GetHeroShortName(head.HeroID) + "」，点击左侧「同意换」生效", 2.6f);
                    }
                }
            }
        }

        private static void HideSwapButtons()
        {
            foreach (KeyValuePair<int, GameObject> kv in _swapBtnBySlot)
            {
                if (kv.Value != null && kv.Value.activeSelf) kv.Value.SetActive(false);
            }
            _swapBtnBySlot.Clear();
        }

        private static void HideBpExtras(PVPHeroSelectCtrl ctrl)
        {
            HideSwapButtons();
            if (ctrl != null && ctrl.BanInfo != null && ctrl.BanInfo.activeSelf)
            {
                ctrl.BanInfo.SetActive(false);
            }
            if (ctrl != null && ctrl.heroList != null && (_bpBannedIconIds.Count > 0 || _bpGrayedIconIds.Count > 0))
            {
                for (int i = 0; i < ctrl.heroList.Count; i++)
                {
                    PVPHeroIconCtrl ic = ctrl.heroList[i];
                    if (ic == null) continue;
                    int k = ic.GetInstanceID();
                    if (_bpBannedIconIds.Remove(k))
                    {
                        try { ic.SetBan(false); } catch { }
                    }
                    if (_bpGrayedIconIds.Remove(k))
                    {
                        try
                        {
                            ic.BeOtherSelected(false);
                            if (ic.icon != null && ic.icon.gameObject != null)
                            {
                                PauseEffect.MakeGray(ic.icon.gameObject, false);
                                ic.icon.alpha = 1.0f;
                            }
                        }
                        catch { }
                    }
                }
            }
        }

        private static void OnSwapBtnClicked(GameObject go)
        {
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (go == null || !IsActiveBpRoom(snap) || snap.Bp.Stage != "ADJUST") return;
            int targetSlot = -1;
            foreach (KeyValuePair<int, GameObject> kv in _swapBtnBySlot)
            {
                if (kv.Value == go)
                {
                    targetSlot = kv.Key;
                    break;
                }
            }
            if (targetSlot < 0) return;

            int mySlot = WemobaLanSession.MySlot;
            for (int i = 0; i < snap.Bp.SwapOffers.Count; i++)
            {
                BpSwapOfferData off = snap.Bp.SwapOffers[i];
                if (off.FromSlot == targetSlot && off.ToSlot == mySlot)
                {
                    WemobaLanSession.RequestBpSwapAccept(targetSlot);
                    WemobaLanNativeRoomUI.ShowToast("已同意交换英雄！");
                    return;
                }
            }
            WemobaLanSession.RequestBpSwapRequest(targetSlot);
            WemobaLanNativeRoomUI.ShowToast("已向队友发送交换英雄请求（人机队友即时互换）");
        }

        // ==================== Hero Select Input Interceptors ====================

        internal static bool HandleHeroIconClick(PVPHeroSelectCtrl ctrl, GameObject go, int clickedHeroId)
        {
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (!IsActiveBpRoom(snap)) return false;

            BpStateViewData bp = snap.Bp;
            if (bp.Stage == "ADJUST")
            {
                WemobaLanNativeRoomUI.ShowToast("调整阶段不可更改英雄，可切换皮肤、召唤师技能或点「换」与队友互换");
                return true;
            }
            if (clickedHeroId <= 0) return true;

            if (bp.IsHeroBanned(clickedHeroId))
            {
                WemobaLanNativeRoomUI.ShowToast("该英雄已被禁用");
                return true;
            }
            if (bp.Stage == "PICK" && IsHeroGloballyPicked(snap, bp, clickedHeroId))
            {
                WemobaLanNativeRoomUI.ShowToast("该英雄已被其他玩家选择");
                return true;
            }

            _localBpHoverHeroId = clickedHeroId;
            if (ctrl != null)
            {
                try { ctrl.SelectHeroFuc(go); } catch { }
            }
            WemobaLanSession.RequestBpHover(clickedHeroId);
            RefreshHeroSelectBp(ctrl, snap);
            return true;
        }

        internal static bool HandleConfirmClick(PVPHeroSelectCtrl ctrl)
        {
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (!IsActiveBpRoom(snap)) return false;

            BpStateViewData bp = snap.Bp;
            int mySlot = WemobaLanSession.MySlot;

            if (bp.Stage == "ADJUST")
            {
                if (WemobaLanSession.IsHost())
                {
                    if (!WemobaGraphicsQuality.EnsureOnlineHdMapReady(1913)) return true;
                    WemobaLanSession.RequestStartMatch();
                }
                else
                {
                    WemobaLanNativeRoomUI.ShowToast("已就绪，等待倒计时结束或房主立即开战");
                }
                return true;
            }

            if (!bp.IsSlotActive(mySlot) || bp.IsSlotLocked(mySlot))
            {
                WemobaLanNativeRoomUI.ShowToast(bp.Stage == "BAN" ? "当前不是你的禁用回合" : "当前不是你的选人回合，可先点击英雄预选");
                return true;
            }

            int chosenHero = _localBpHoverHeroId;
            if (chosenHero <= 0 && ctrl != null && ctrl.heroModel != null && ctrl.heroModel.heroId > 0)
            {
                chosenHero = ctrl.heroModel.heroId;
            }

            if (bp.Stage == "BAN")
            {
                if (chosenHero > 0 && bp.IsHeroBanned(chosenHero))
                {
                    WemobaLanNativeRoomUI.ShowToast("该英雄已被禁用，请另选目标");
                    return true;
                }
                WemobaLanSession.RequestBpLock(chosenHero, 0);
                _localBpHoverHeroId = 0;
                return true;
            }

            // PICK
            if (chosenHero <= 0)
            {
                WemobaLanNativeRoomUI.ShowToast("请先从列表选择一名英雄再锁定");
                return true;
            }
            if (bp.IsHeroBanned(chosenHero))
            {
                WemobaLanNativeRoomUI.ShowToast("该英雄已被禁用，请更换其他英雄");
                return true;
            }
            if (IsHeroGloballyPicked(snap, bp, chosenHero))
            {
                WemobaLanNativeRoomUI.ShowToast("该英雄已被选择，请更换其他英雄");
                return true;
            }
            int chosenSkin = (ctrl != null && ctrl.heroModel != null && ctrl.heroModel.heroId == chosenHero)
                ? (int)ctrl.heroModel.heroSkin
                : 0;
            WemobaLanSession.RequestBpLock(chosenHero, chosenSkin);
            _localBpHoverHeroId = 0;
            return true;
        }

        private static string GetHeroShortName(int heroId)
        {
            if (heroId <= 0) return "";
            try
            {
                string nm = ActorDataBase.GetRoleName(heroId);
                if (!string.IsNullOrEmpty(nm)) return nm;
            }
            catch
            {
            }
            return "英雄#" + heroId;
        }
    }
}
