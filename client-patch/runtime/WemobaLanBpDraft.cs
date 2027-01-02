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
        private static BpStateViewData _clockSnapshot;
        private static UIPanel _clippedGrid;
        private static Vector4 _originalGridClip;
        private static int _banStep = -1;
        private static int _localBpHoverHeroId = 0;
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
            _lastSwapOfferNoticeKey = "";
            _banStep = -1;
            _clockSnapshot = null;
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
            if (bp == null || bp.ServerTimeMs <= 0L || object.ReferenceEquals(_clockSnapshot, bp)) return;
            _clockSnapshot = bp;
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
            if (pv == null || (IsActiveBpRoom(snap) && snap.Bp.Stage == "BAN")) return 0;
            if (pv.HeroId > 0 && WemobaLanDetRandom.IsValidPlayableHero(pv.HeroId))
            {
                return pv.HeroId;
            }
            if (isMySide && IsActiveBpRoom(snap) && snap.Bp.Stage == "PICK")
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

            int banStep = bp.Stage == "BAN" ? bp.StepIndex : -1;
            if (_banStep != banStep)
            {
                _localBpHoverHeroId = 0;
                _banStep = banStep;
            }
            if (bp.Stage == "BAN")
            {
                HideBanDetails(ctrl);
                if (!ctrl.heroListisShow && ctrl.heroList != null && ctrl.heroList.Count > 0)
                    ctrl.changeHeroListFuc(null);
                if (isMyTurn && _localBpHoverHeroId == 0)
                    _localBpHoverHeroId = bp.GetHoverForSlot(mySlot);
            }
            else if (bp.IsSlotLocked(mySlot) || bp.IsHeroBanned(_localBpHoverHeroId) ||
                     IsHeroGloballyPicked(snap, bp, _localBpHoverHeroId))
            {
                _localBpHoverHeroId = 0;
            }

            FitExpandedGrid(ctrl, ctrl.heroListisShow);
            UpdateCountdownLabel(ctrl, bp);
            UpdateStageBannerAndButton(ctrl, snap, bp, mySlot, isHost, isMyTurn);
            RenderBanBar(ctrl, bp);
            SyncBpHeroGrid(ctrl, snap, bp);

            // Timeout picks and reconnects also need the native skin/model setup.
            if (bp.Stage != "BAN" && bp.IsSlotLocked(mySlot)) SyncLockedModel(ctrl, snap, mySlot);
        }

        // Native SelectHeroFuc can overwrite the heads. Wait for the authoritative redraw.
        internal static void RefreshSwapButtons(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap)
        {
            if (snap.Bp.Stage == "ADJUST") RenderSwapButtons(ctrl, snap, snap.Bp, WemobaLanSession.MySlot);
            else HideSwapButtons();
        }

        // The native expanded list reaches y=190 and otherwise covers the ban bar at y=136.
        private static void FitExpandedGrid(PVPHeroSelectCtrl ctrl, bool expanded)
        {
            UIScrollView scroll = ctrl.heroItemContain;
            if (scroll == null || scroll.panel == null) return;
            UIPanel panel = scroll.panel;
            if (expanded && _clippedGrid != panel)
            {
                _clippedGrid = panel;
                _originalGridClip = panel.baseClipRegion;
                Vector4 clip = _originalGridClip;
                // Keep the grid below BanInfo and above the native voice/chat controls at y=-263.
                float top = Mathf.Min(84f, clip.y + clip.w * 0.5f);
                float bottom = Mathf.Max(-218f, clip.y - clip.w * 0.5f);
                clip.y = (top + bottom) * 0.5f;
                clip.w = top - bottom;
                panel.baseClipRegion = clip;
                scroll.ResetPosition();
            }
            else if (!expanded && _clippedGrid == panel)
            {
                panel.baseClipRegion = _originalGridClip;
                _clippedGrid = null;
                scroll.ResetPosition();
            }
        }

        internal static void HideBanDetails(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl.skinList != null && ctrl.skinList.gameObject.activeSelf) ctrl.skinList.gameObject.SetActive(false);
            WemobaLanNativeRoomUI.LayoutHeroListButton(ctrl);
            if (ctrl.heroInfoObj != null && ctrl.heroInfoObj.activeSelf) ctrl.heroInfoObj.SetActive(false);
            if (ctrl.heroPBtn != null && ctrl.heroPBtn.activeSelf) ctrl.heroPBtn.SetActive(false);
            if (ctrl.pvpPro != null && ctrl.pvpPro.gameObject.activeSelf) ctrl.pvpPro.gameObject.SetActive(false);
            if (ctrl.pvePro != null && ctrl.pvePro.gameObject.activeSelf) ctrl.pvePro.gameObject.SetActive(false);
            if (ctrl.heroModel != null && ctrl.heroModel.heroId != 0) ctrl.heroModel.RemoveHero();
            PVPHeroTalentSkillChooseCtrl choose = ctrl.TalentSkillChooseCtrl;
            if (choose != null)
            {
                if (choose.TalentSkillObj != null && choose.TalentSkillObj.activeSelf) choose.TalentSkillObj.SetActive(false);
                if (choose.NoTalentSkillObj != null && choose.NoTalentSkillObj.activeSelf) choose.NoTalentSkillObj.SetActive(false);
            }
            if (ctrl.HerosTalentSkillCtrl != null) ctrl.HerosTalentSkillCtrl.HideTalentSkill();
        }

        internal static void TickCountdown(PVPHeroSelectCtrl ctrl)
        {
            RoomSnapshotData snap = WemobaLanSession.CurrentRoom;
            if (ctrl == null || !IsActiveBpRoom(snap)) return;
            float now = Time.realtimeSinceStartup;
            FitExpandedGrid(ctrl, ctrl.heroListisShow);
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
            string title;
            string button;
            bool enabled = isMyTurn;
            string side = bp.ActiveTeam == WemobaLanSession.MyTeam ? "我方" : "敌方";
            if (bp.Stage == "BAN")
            {
                title = isMyTurn ? "轮到你禁用英雄" : "等待" + side + "禁用英雄…";
                if (isMyTurn && _localBpHoverHeroId > 0) title = "确认禁用：" + GetHeroShortName(_localBpHoverHeroId);
                button = !isMyTurn ? "等待禁用" : (_localBpHoverHeroId > 0 ? "确认禁用" : "空禁跳过");
            }
            else if (bp.Stage == "PICK")
            {
                bool locked = bp.IsSlotLocked(mySlot);
                title = isMyTurn ? "轮到你选人！超时将锁定预选或随机分配" : "等待" + side + "选人" + (locked ? "" : "（可预选，超时将锁预选或随机）");
                button = isMyTurn ? "锁定英雄" : (locked ? "已锁定" : "等待选人");
            }
            else
            {
                int ready = 0, total = 0;
                bool mine = false;
                for (int i = 0; i < snap.Players.Count; i++)
                {
                    RoomPlayerView player = snap.Players[i];
                    if (player == null || player.IsAi || !player.Connected) continue;
                    total++;
                    if (player.Ready) ready++;
                    if (player.Slot == mySlot) mine = player.Ready;
                }
                title = "最终调整：可换皮肤/技能，点队友「换」互换英雄";
                button = (!mine ? "确认就绪" : (isHost ? "立即开战" : "已就绪")) + "(" + ready + "/" + total + ")";
                enabled = !mine || isHost;
            }
            SetStartButtonText(ctrl.startBtn, button, enabled);
            Transform bar = ctrl.BanInfo != null ? ctrl.BanInfo.transform.Find("01") : null;
            if (bar == null) return;
            bar.gameObject.SetActive(true);
            SetCenteredText(bar.GetComponentInChildren(typeof(UILabel)) as UILabel, title, 420, 0f, 10f);
        }

        private static void SetCenteredText(UILabel label, string text, int width, float x, float y)
        {
            if (label == null) return;
            label.pivot = UIWidget.Pivot.Center;
            label.alignment = NGUIText.Alignment.Center;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.maxLineCount = 1;
            label.width = width;
            label.height = 28;
            label.transform.localPosition = new Vector3(x, y, 0f);
            label.text = text;
        }

        internal static void SetStartButtonText(GameObject btn, string text, bool enabled)
        {
            if (btn == null) return;
            UIButton button = btn.GetComponent(typeof(UIButton)) as UIButton;
            if (button != null) button.isEnabled = enabled;
            Collider col = btn.GetComponent(typeof(Collider)) as Collider;
            if (col != null) col.enabled = enabled;
            // Some prefabs have a baked zhandou_1 caption underneath the dynamic label.
            Transform art = btn.transform.Find("label");
            if (art != null && art.GetComponent(typeof(UISprite)) != null && art.GetComponent(typeof(UILabel)) == null)
                art.gameObject.SetActive(false);
            Component[] labels = btn.GetComponentsInChildren(typeof(UILabel), true);
            for (int i = 0; i < labels.Length; i++)
            {
                UILabel label = labels[i] as UILabel;
                if (label == null) continue;
                label.overflowMethod = UILabel.Overflow.ShrinkContent;
                label.maxLineCount = 1;
                label.width = 168;
                label.height = 32;
                label.text = text;
            }
        }

        private static void RenderBanBar(PVPHeroSelectCtrl ctrl, BpStateViewData bp)
        {
            if (ctrl.BanInfo == null) return;
            if (!ctrl.BanInfo.activeSelf) ctrl.BanInfo.SetActive(true);
            bool blue = WemobaLanSession.MyTeam == 1;
            int count = bp.BansPerTeam > 0 ? bp.BansPerTeam : 2;
            int preview = 0;
            if (bp.Stage == "BAN" && bp.ActiveSlots.Count > 0)
            {
                int actor = bp.ActiveSlots[0];
                preview = actor == WemobaLanSession.MySlot ? _localBpHoverHeroId : bp.GetHoverForSlot(actor);
            }
            bool ours = bp.ActiveTeam == WemobaLanSession.MyTeam;
            UpdateBanSideSlots(ctrl.myBanCtrl, blue ? bp.BlueBans : bp.RedBans, count, true, ours ? preview : 0);
            UpdateBanSideSlots(ctrl.enBanCtrl, blue ? bp.RedBans : bp.BlueBans, count, false, ours ? 0 : preview);
        }

        private static void UpdateBanSideSlots(HeroHeadCtrl primary, List<int> ids, int count, bool ours, int preview)
        {
            if (primary == null || primary.transform.parent == null) return;
            Transform parent = primary.transform.parent;
            string prefix = ExtraBanPrefix + (ours ? "My_" : "En_");
            // Border is 116 * 0.75 wide. Use absolute positions to avoid drift on refresh.
            const float stride = 88f;
            float span = (count - 1) * stride;
            float left = ours ? -254f - span : 254f;
            Transform title = primary.transform.Find("Label");
            if (title != null)
                SetCenteredText(title.GetComponent(typeof(UILabel)) as UILabel, ours ? "我方禁用" : "敌方禁用", 120, span / 2f, 56f);
            for (int i = 0; i < 3; i++)
            {
                Transform slot = i == 0 ? primary.transform : parent.Find(prefix + i);
                if (i >= count)
                {
                    if (slot != null) slot.gameObject.SetActive(false);
                    continue;
                }
                if (slot == null)
                {
                    GameObject clone = NGUITools.AddChild(parent.gameObject, primary.gameObject);
                    if (clone == null) continue;
                    clone.name = prefix + i;
                    slot = clone.transform;
                    slot.localScale = primary.transform.localScale;
                }
                if (i > 0)
                {
                    Transform dup = slot.Find("Label");
                    if (dup != null) dup.gameObject.SetActive(false);
                }
                slot.localPosition = new Vector3(left + i * stride, 0f, 0f);
                slot.gameObject.SetActive(true);
                bool done = i < ids.Count;
                int hero = done ? ids[i] : (i == ids.Count ? preview : 0);
                ApplyBanPortrait(slot.GetComponent(typeof(HeroHeadCtrl)) as HeroHeadCtrl, hero, done);
            }
        }

        private static void ApplyBanPortrait(HeroHeadCtrl head, int heroId, bool done)
        {
            if (head == null || head.icon == null) return;
            // In UI_Select, Sprite is wenhao- and empty is the ban- overlay.
            Transform question = head.transform.Find("hero/Sprite");
            Transform empty = head.transform.Find("hero/empty");
            if (question != null) question.gameObject.SetActive(!done && heroId == 0);
            if (empty != null) empty.gameObject.SetActive(done && heroId == 0);
            if (heroId > 0)
            {
                MBHeroData hd = HeroCache.GetHeroDataByID(heroId, false);
                if (hd == null) hd = MBHeroData.CreateHeroDataById(heroId);
                if (hd != null) head.UpdateHead(hd, false);
                head.icon.color = new Color(1f, 1f, 1f, done ? 1f : 0.55f);
            }
            else
            {
                head.HeroID = 0;
                head.icon.material = null;
                head.icon.mainTexture = done ? Texture2D.whiteTexture : null;
                head.icon.color = done ? new Color(0.28f, 0.28f, 0.28f, 1f) : Color.clear;
            }
        }

        // Native SetBan(false) still writes LockFlag.Ban, poisoning pooled icons.
        private static void SetBanVisual(PVPHeroIconCtrl icon, bool banned)
        {
            icon.SetHeadEnable(banned);
            if (icon.banObj != null) icon.banObj.SetActive(banned);
        }

        private static void SyncBpHeroGrid(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, BpStateViewData bp)
        {
            if (ctrl == null || ctrl.heroList == null) return;
            WemobaLanNativeRoomUI.EnsureOnlineHeroIconsClickBound(ctrl);
            for (int i = 0; i < ctrl.heroList.Count; i++)
            {
                PVPHeroIconCtrl ic = ctrl.heroList[i];
                if (ic == null || ic.heroID <= 0) continue;
                int key = ic.GetInstanceID();

                bool banned = bp.IsHeroBanned(ic.heroID);
                bool picked = !banned && IsHeroGloballyPicked(snap, bp, ic.heroID);

                try
                {
                    if (bp.Stage == "BAN" || ctrl.heroModel == null || ctrl.heroModel.heroId == 0)
                        ic.Selected(bp.Stage == "BAN" && _localBpHoverHeroId == ic.heroID);
                    if (banned)
                    {
                        SetBanVisual(ic, true);
                        _bpBannedIconIds[key] = true;
                        _bpGrayedIconIds.Remove(key);
                    }
                    else
                    {
                        if (_bpBannedIconIds.Remove(key))
                        {
                            SetBanVisual(ic, false);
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

        private static void SyncLockedModel(PVPHeroSelectCtrl ctrl, RoomSnapshotData snap, int mySlot)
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
            if (ctrl.heroModel.heroId == me.HeroId && ctrl.heroInfoObj != null && ctrl.heroInfoObj.activeSelf) return;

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
                bool show = (idx < teamSize && serverSlot != mySlot && head.gameObject.activeSelf && head.HeroID > 0);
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

                SetStartButtonText(btnGo, incomingOffer ? "同意换" : (outgoingOffer ? "已发换" : "换"), true);
                UILabel lbl = btnGo.GetComponentInChildren(typeof(UILabel)) as UILabel;
                if (lbl != null)
                {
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

        internal static void ClosePanel(PVPHeroSelectCtrl ctrl)
        {
            if (ctrl == null) return;
            if (_clockSnapshot != null && ctrl.heroListisShow)
            {
                ctrl.heroListisShow = false;
                if (ctrl.heroItemPanel != null)
                {
                    TweenPosition tween = ctrl.heroItemPanel.GetComponent(typeof(TweenPosition)) as TweenPosition;
                    if (tween != null) tween.enabled = false;
                    ctrl.heroItemPanel.transform.localPosition = Vector3.zero;
                }
                if (ctrl.heroListBtn != null) ctrl.heroListBtn.transform.localScale = Vector3.one;
            }
            FitExpandedGrid(ctrl, false);
            HideBpExtras(ctrl);
            ResetSessionState();
            SetStartButtonText(ctrl.startBtn, "确 定", true);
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
                        try
                        {
                            SetBanVisual(ic, false);
                        }
                        catch { }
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

            if (bp.Stage == "BAN" && !bp.IsSlotActive(WemobaLanSession.MySlot))
            {
                WemobaLanNativeRoomUI.ShowToast("当前不是你的禁用回合");
                return true;
            }
            if (bp.IsSlotLocked(WemobaLanSession.MySlot))
            {
                WemobaLanNativeRoomUI.ShowToast("英雄已锁定，调整阶段可与队友交换");
                return true;
            }
            if (bp.Stage == "PICK")
            {
                if (ctrl == null) return true;
                ctrl.SelectHeroFuc(go);
                if (ctrl.heroModel == null || ctrl.heroModel.heroId != clickedHeroId)
                {
                    return true;
                }
                if (WemobaLanSession.SyncLocalSummonerSkillFromTalentMgr(clickedHeroId))
                    WemobaLanSession.RequestSelectHero(clickedHeroId, (int)ctrl.heroModel.heroSkin, false, 1);
            }
            _localBpHoverHeroId = clickedHeroId;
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
                if (!WemobaGraphicsQuality.EnsureOnlineHdMapReady(1913)) return true;
                if (!WemobaLanSession.IsLocalPlayerReadyInSnapshot())
                {
                    // Flush skill/skin changes before the last lock can start loading.
                    if (ctrl != null && ctrl.heroModel != null && ctrl.heroModel.heroId > 0)
                        WemobaLanSession.RequestSelectHero(ctrl.heroModel.heroId, (int)ctrl.heroModel.heroSkin, false, 1);
                    WemobaLanSession.RequestBpLock(0, 0);
                }
                else if (WemobaLanSession.IsHost())
                {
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
            if (bp.Stage == "PICK" && chosenHero <= 0 && ctrl != null && ctrl.heroModel != null && ctrl.heroModel.heroId > 0)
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
