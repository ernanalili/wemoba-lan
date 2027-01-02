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
        static int ownerId, ownerRole;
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
            readonly Vector3 origin, bodyScale, bodyPosition, namePosition;
            readonly int bgWidth, bodyWidth, nameWidth, fontSize, spacing;
            string measuredText, rendered, originalText;
            Camera cam;
            MobaSkillData lastData;
            int lastLevel;
            readonly int[] values = new int[WemobaSkillDescriptions.variables.Length];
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
                bodyPosition = tip.decTxt1.transform.localPosition;
                bodyWidth = tip.decTxt1.width;
                fontSize = tip.decTxt1.fontSize;
                spacing = tip.decTxt1.spacingY;
                if (bg != null) bgWidth = bg.width;
                if (tip.nameTxt != null)
                {
                    namePosition = tip.nameTxt.transform.localPosition;
                    nameWidth = tip.nameTxt.width;
                }
            }

            internal void Restore()
            {
                if (Tip == null) return;
                Tip.transform.localPosition = origin;
                if (bg != null) bg.width = bgWidth;
                if (Tip.nameTxt != null)
                {
                    Tip.nameTxt.width = nameWidth;
                    Tip.nameTxt.transform.localPosition = namePosition;
                }
                if (Tip.decTxt1 == null) return;
                Tip.decTxt1.width = bodyWidth;
                Tip.decTxt1.fontSize = fontSize;
                Tip.decTxt1.spacingY = spacing;
                Tip.decTxt1.transform.localPosition = bodyPosition;
                Tip.decTxt1.transform.localScale = bodyScale;
                if (rendered != null && Tip.decTxt1.text == rendered) Tip.decTxt1.text = originalText;
            }

            internal void UpdateDescription(PlaySkill button, float now)
            {
                if (generation == WemobaSkillDescriptions.Generation && now < nextUpdate) return;
                BattleActor actor = owner;
                if (actor == null || actor.actorInfo == null || actor.actorInfo.attrib == null || actor.actorInfo.RoleData == null || button.SkillParam == null) return;
                int cap = button.SkillParam.iCapIndex;
                MobaSkill skill = PlaySkill.GetHeroSkillByCapIndex(cap);
                MobaSkillData data = skill == null ? ActorDataBase.GetRoleSkill(actor.roleID, cap) : skill.skillData;
                if (data == null) return;
                nextUpdate = now + 0.25f;
                int level = (int)actor.actorInfo.RoleData.Level;
                bool changed = lastData != data || lastLevel != level || generation != WemobaSkillDescriptions.Generation;
                for (int i = 0; i < values.Length; ++i)
                {
                    int value = actor.actorInfo.attrib.GetAttr(WemobaSkillDescriptions.variables[i]);
                    if (values[i] != value) changed = true;
                    values[i] = value;
                }
                if (Tip.decTxt1.text != rendered) originalText = Tip.decTxt1.text;
                if (changed)
                {
                    generation = WemobaSkillDescriptions.Generation;
                    lastData = data;
                    lastLevel = level;
                    rendered = "[F4D7A5]" + WemobaSkillDescriptions.Render(data, actor.actorInfo) + "[-]";
                }
                if (Tip.decTxt1.text != rendered) Tip.decTxt1.text = rendered;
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
                if (bg == null || bg.width <= 0 || bg.height <= 0 || Screen.height <= 0) return;
                if (cam == null || !cam.enabled) cam = NGUITools.FindCameraForLayer(bg.gameObject.layer);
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
                        if (body.height > 0 && bodyScale.y > 0f && height > MaxY - MinY - 2f / cam.pixelHeight)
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
            ownerId = ownerRole = 0;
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

        // PVE retains the previous hero's buttons under inactive containers.
        static void CollectTree(Transform root)
        {
            if (!root.gameObject.activeInHierarchy) return;
            PlaySkill button = root.GetComponent(typeof(PlaySkill)) as PlaySkill;
            if (button != null && button.enabled && !scanned.Contains(button)) scanned.Add(button);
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
            if (BattleUitls.CurrentBattle == null || WemobaLanSession.IsOfficialRankedMatch())
            {
                if (nextScan != 0) Reset();
                return;
            }
            float now = Time.realtimeSinceStartup;
            BattleActor current = BattleUitls.GetOwnerControlledActor();
            int currentId = current != null ? current.ActorId : 0;
            int role = current != null ? current.roleID : 0;
            bool switched = current != owner || currentId != ownerId || role != ownerRole;
            if (switched || (list == null && tips != null) || (list != null && !list.gameObject.activeInHierarchy)) Reset();
            if (now >= nextScan)
            {
                owner = current;
                ownerId = currentId;
                ownerRole = role;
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
                if (button == null || !button.enabled || !button.gameObject.activeInHierarchy) { Reset(); return; }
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
                view.UpdateDescription(button, now);
                view.Layout();
            }
        }
    }
}
