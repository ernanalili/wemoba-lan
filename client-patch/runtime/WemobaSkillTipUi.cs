using System.Collections.Generic;
using MAMI;
using MAMI_Logic;
using Moba;
using Moba.Skill;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaSkillTipUi
    {
        static SkillListCtrl list;
        static BattleActor owner;
        static int ownerId;
        static readonly List<PlaySkill> buttons = new List<PlaySkill>();
        static readonly List<PlaySkill> scanned = new List<PlaySkill>();
        const int WideBgW = 520, PadX = 18;
        const float MinY = 0.02f, MaxY = 0.96f;
        static TipView[] tips;
        static float nextScan;

        private sealed class TipView
        {
            internal readonly SkillTipInfo Tip;
            readonly UISprite bg;
            readonly Vector3 origin, bodyScale;
            string measuredText;
            int measuredWidth, generation;
            float unitHeight, nextUpdate;

            internal TipView(SkillTipInfo tip)
            {
                Tip = tip;
                bg = (UISprite)tip.GetComponent(typeof(UISprite));
                // SetActive may precede UIRect's first Update on this show.
                if (bg != null) bg.ResetAnchors();
                origin = tip.transform.localPosition;
                bodyScale = tip.decTxt1.transform.localScale;
            }

            internal void Restore()
            {
                if (Tip == null) return;
                Tip.transform.localPosition = origin;
                if (Tip.decTxt1 != null) Tip.decTxt1.transform.localScale = bodyScale;
            }

            internal void UpdateDescription(PlaySkill button, float now)
            {
                if (generation == WemobaSkillDescriptions.Generation && now < nextUpdate) return;
                BattleActor actor = BattleUitls.GetOwnerControlledActor();
                if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null || actor.actorInfo.RoleData == null || button.SkillParam == null) return;
                int cap = button.SkillParam.iCapIndex;
                MobaSkill skill = PlaySkill.GetHeroSkillByCapIndex(cap);
                MobaSkillData data = skill == null ? ActorDataBase.GetRoleSkill(actor.roleID, cap) : skill.skillData;
                if (data == null) return;
                nextUpdate = now + 0.25f;
                generation = WemobaSkillDescriptions.Generation;
                string text = "[F4D7A5]" + WemobaSkillDescriptions.Render(data, actor.actorInfo) + "[-]";
                if (Tip.decTxt1.text != text) Tip.decTxt1.text = text;
            }

            static void Align(UILabel label, int width)
            {
                if (label == null) return;
                label.width = width;
                Vector3 p = label.transform.localPosition;
                p.x = -width / 2;
                label.transform.localPosition = p;
            }

            float Measure(int font, int spacing)
            {
                UILabel body = Tip.decTxt1;
                body.fontSize = font;
                body.spacingY = spacing;
                body.MarkAsChanged();
                // The bottom anchor calls UILabel.GetSides, processing ResizeHeight immediately.
                bg.UpdateAnchors();
                return bg.height * unitHeight;
            }

            internal void Layout()
            {
                if (bg == null || Screen.height <= 0) return;
                Camera cam = NGUITools.FindCameraForLayer(bg.gameObject.layer);
                if (cam == null || cam.pixelWidth <= 0 || cam.pixelHeight <= 0) return;
                Transform root = bg.transform;
                root.localPosition = origin;
                float left = WemobaSkillMargin.GetBattleLeftInsetRatio((float)Screen.width / Screen.height);
                float right = 1f - WemobaSkillMargin.GetBattleRightInsetRatio();
                // worldCorners already includes the slot's lossyScale and custom HUD scale.
                Vector3[] corners = bg.worldCorners;
                Vector3 top = cam.WorldToViewportPoint(corners[1]);
                float dx = (cam.WorldToViewportPoint(corners[2]).x - top.x) / bg.width;
                float dy = (top.y - cam.WorldToViewportPoint(corners[0]).y) / bg.height;
                if (dx <= 0f || dy <= 0f) return;
                int width = Mathf.Min(WideBgW, Mathf.FloorToInt((right - left) * 0.58f / dx)) & ~1;
                if (width <= PadX * 2) return;
                UILabel body = Tip.decTxt1;
                if (width != measuredWidth || !Mathf.Approximately(dy, unitHeight) || measuredText != body.text)
                {
                    measuredWidth = width;
                    measuredText = body.text;
                    unitHeight = dy;
                    bg.width = width;
                    body.transform.localScale = bodyScale;
                    Align(body, width - PadX * 2);
                    Align(Tip.nameTxt, width - PadX * 2);
                    if (Measure(22, 8) > 0.82f && Measure(20, 5) > 0.88f)
                    {
                        float height = Measure(18, 3);
                        // With oversized controls even the smallest tier can exceed the entire safe area.
                        if (height > MaxY - MinY - 2f / cam.pixelHeight)
                        {
                            float excess = (height - (MaxY - MinY) + 2f / cam.pixelHeight) / dy;
                            float fit = 1f - Mathf.Ceil(excess) / (body.height * bodyScale.y);
                            body.transform.localScale = bodyScale * fit;
                            bg.UpdateAnchors();
                        }
                    }
                }

                corners = bg.worldCorners;
                Vector3 lo = cam.WorldToViewportPoint(corners[0]);
                Vector3 hi = cam.WorldToViewportPoint(corners[2]);
                float w = cam.pixelWidth, h = cam.pixelHeight;
                float x = Mathf.Clamp(Mathf.Round(lo.x * w), Mathf.Ceil(left * w), Mathf.Floor((right - hi.x + lo.x) * w));
                float y = Mathf.Clamp(Mathf.Round(hi.y * h), Mathf.Ceil((MinY + hi.y - lo.y) * h), Mathf.Floor(MaxY * h));
                Vector3 pivot = cam.WorldToViewportPoint(root.position);
                pivot.x += x / w - lo.x;
                pivot.y += y / h - hi.y;
                root.position = cam.ViewportToWorldPoint(pivot);
            }
        }

        static void RestoreTips()
        {
            if (tips != null)
                for (int i = 0; i < tips.Length; ++i)
                    if (tips[i] != null) tips[i].Restore();
            tips = null;
        }

        internal static void Reset()
        {
            RestoreTips();
            list = null;
            owner = null;
            ownerId = 0;
            buttons.Clear();
            scanned.Clear();
            nextScan = 0;
        }

        static void Collect(GameObject[] slots)
        {
            if (slots == null) return;
            for (int i = 0; i < slots.Length; ++i)
            {
                if (slots[i] == null) continue;
                CollectTree(slots[i].transform);
            }
        }

        // Walk inactive slots too. PVE retains the previous hero's hidden skill buttons.
        static void CollectTree(Transform root)
        {
            PlaySkill button = root.GetComponent(typeof(PlaySkill)) as PlaySkill;
            if (button != null && !scanned.Contains(button)) scanned.Add(button);
            for (int i = 0; i < root.childCount; ++i) CollectTree(root.GetChild(i));
        }

        static bool ButtonsChanged()
        {
            if (scanned.Count != buttons.Count) return true;
            for (int i = 0; i < buttons.Count; ++i)
                if (scanned[i] != buttons[i]) return true;
            return false;
        }

        internal static void Tick()
        {
            if (BattleUitls.CurrentBattle == null)
            {
                if (nextScan != 0) Reset();
                return;
            }
            float now = Time.realtimeSinceStartup;
            BattleActor current = BattleUitls.GetOwnerControlledActor();
            int currentId = current != null ? current.ActorId : 0;
            bool switched = current != owner || currentId != ownerId;
            if (switched || (list == null && tips != null)) Reset();
            if (now >= nextScan)
            {
                owner = current;
                ownerId = currentId;
                nextScan = now + 0.5f;
                if (list == null) list = Object.FindObjectOfType(typeof(SkillListCtrl)) as SkillListCtrl;
                if (list == null) return;
                Collect(list.MiddleSkillContainer);
                Collect(list.downSlots);
                Collect(list.CanUseItemContainer);
                if (ButtonsChanged())
                {
                    RestoreTips();
                    buttons.Clear();
                    buttons.AddRange(scanned);
                    if (buttons.Count > 0) tips = new TipView[buttons.Count];
                }
                scanned.Clear();
            }
            for (int i = 0; i < buttons.Count; ++i)
            {
                PlaySkill button = buttons[i];
                if (button == null) { Reset(); return; }
                TipView view = tips[i];
                bool visible = button.isSkillTipShow && button.skillTip != null && button.skillTip.activeInHierarchy;
                if (view != null && (!visible || view.Tip == null || view.Tip.gameObject != button.skillTip))
                {
                    view.Restore();
                    view = tips[i] = null;
                }
                if (!visible) continue;
                SkillTipInfo tip = view != null ? view.Tip : (SkillTipInfo)button.skillTip.GetComponent(typeof(SkillTipInfo));
                if (tip == null || tip.decTxt1 == null || !tip.decTxt1.enabled || !tip.decTxt1.gameObject.activeInHierarchy) continue;
                if (view == null) view = tips[i] = new TipView(tip);
                if (!WemobaLanSession.IsOfficialRankedMatch()) view.UpdateDescription(button, now);
                view.Layout();
            }
        }
    }
}
