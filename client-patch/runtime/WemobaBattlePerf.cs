using System.Collections.Generic;
using MAMI;
using MAMI_Logic;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    public static class WemobaBattlePerf
    {
        // LocalBattleDriver only. A simulation step is indivisible. Never start
        // another one after the deadline or turn a stall into unbounded debt.
        private static int lastFrame = -1;
        public static void StepLocal(LocalBattleDriver d)
        {
            int frame = Time.frameCount;
            if (!d.m_bBattleRuning || d.m_bBattleIsFinished || frame == lastFrame) return;
            lastFrame = frame;
            float start = Time.realtimeSinceStartup;
            int fps = d.mCreationParams.framePerSecond;
            if (fps <= 0)
            {
                Debug.LogError("[WemobaBattlePerf] Invalid local framePerSecond=" + fps);
                return;
            }
            // Both stock users of this field are patched. Keep only unconsumed
            // seconds here so long matches do not lose sub-frame precision.
            float interval = 1f / fps;
            d.fCurrElaspedTime = Mathf.Min(d.fCurrElaspedTime + Time.deltaTime, 2 * interval);
            if (d.HalveNeedFrameTick)
            {
                d.HalveFramTick2(d.HalveInterval, d.HalveFrame);
                return;
            }
            int due = (int)(d.fCurrElaspedTime * fps + 0.000001f);
            for (int i = 0; i < 2 && i < due && d.m_bBattleRuning; ++i)
            {
                if (Time.realtimeSinceStartup - start >= 0.012f || d.CurrentBattle == null) break;
                d.fCurrElaspedTime -= interval;
                if (d.fCurrElaspedTime < 0) d.fCurrElaspedTime = 0;
                long prev = d.lCurrFrame++;
                d.lCurrFrameInterval = d.lCurrFrame * 10000 / DecimalMath.iFramesPerSecond
                                     - prev * 10000 / DecimalMath.iFramesPerSecond;
                d.DoLogicFrame(d.lCurrFrameInterval, 1, i + 1 == due);
                if (d.m_bWillEndBattle)
                {
                    d.m_bBattleIsFinished = true;
                    CoreEntry.transActionMgr.CleanBattle();
                    break;
                }
                if (d.HalveNeedFrameTick) break;
            }
        }

        private static readonly string[] Seconds = Numbers(181, "0");
        private static readonly string[] TwoDigits = Numbers(100, "00");
        private static readonly string[] Clocks = new string[6000];
        private static string[] Numbers(int count, string format)
        {
            string[] table = new string[count];
            for (int i = 0; i < count; ++i) table[i] = i.ToString(format);
            return table;
        }

        public static void CooldownLabel(UILabel label, int seconds)
        {
            string text = seconds >= 0 && seconds < Seconds.Length ? Seconds[seconds] : seconds.ToString();
            if (label.text != text) label.text = text;
        }

        public static string Clock(int minutes, int seconds)
        {
            if (minutes < 0 || minutes >= 100 || seconds < 0 || seconds >= 60)
                return minutes.ToString("00") + ":" + seconds.ToString("00");
            int key = minutes * 60 + seconds;
            if (Clocks[key] == null) Clocks[key] = TwoDigits[minutes] + ":" + TwoDigits[seconds];
            return Clocks[key];
        }

        // Batch cooldown and portrait changes independently of moving HUD geometry.
        private static int sampled = -1, mask, portrait, hud, maskHigh, portraitHigh;
        private static bool maskDue, portraitDue, hudDue, maskHighDue, portraitHighDue, highRefresh;
        private static bool Due(ref int bucket, int value)
        {
            if (bucket == value) return false;
            bucket = value;
            return true;
        }

        private static void Sample()
        {
            int frame = Time.frameCount;
            if (sampled == frame) return;
            sampled = frame;
            float time = Time.unscaledTime;
            maskDue = Due(ref mask, (int)(time * 15));
            maskHighDue = Due(ref maskHigh, (int)(time * 24));
            portraitDue = Due(ref portrait, (int)(time * 10));
            portraitHighDue = Due(ref portraitHigh, (int)(time * 15));
            highRefresh = WemobaGraphicsQuality.ResolveTargetFps() > 60;
            hudDue = highRefresh || Due(ref hud, (int)(time * 30));
        }

        private static bool Reduced()
        {
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            return pic == 0 || pic == 2;
        }

        public static void Fill(UISprite sprite, float value)
        {
            Sample();
            bool due = Reduced() ? maskDue : maskHighDue;
            if (due || value <= 0 || value >= 1 || sprite.fillAmount == 0 || sprite.fillAmount == 1)
                if (sprite.fillAmount != value) sprite.fillAmount = value;
        }

        public static bool SkipPortrait()
        {
            Sample();
            return Reduced() ? !portraitDue : !portraitHighDue;
        }

        public static void PortraitIcon(UISprite sprite, string name)
        {
            if (sprite.spriteName != name) sprite.spriteName = name;
        }

        // There are separate HUDText pools for each target and damage type.
        // Limit the live set across pools, returning entries to their own owner.
        private static readonly HUDText[] owners = new HUDText[32];
        private static readonly HUDText.Entry[] entries = new HUDText.Entry[32];
        private static int tracked;

        internal static void ResetHud()
        {
            System.Array.Clear(owners, 0, owners.Length);
            System.Array.Clear(entries, 0, entries.Length);
            tracked = 0;
        }

        public static void TrackText(HUDText text)
        {
            HUDText.Entry added = text.mList[text.mList.Count - 1];
            int pic = WemobaGraphicsQuality.GetPictureToggle();
            int cap = pic == 2 ? 10 : (pic == 0 ? 16 : (pic == 1 ? 24 : 32));
            int kept = 0;
            for (int i = 0; i < tracked; ++i)
            {
                HUDText owner = owners[i];
                HUDText.Entry entry = entries[i];
                if (owner == null || entry == added || !owner.mList.Contains(entry)) continue;
                owners[kept] = owner;
                entries[kept++] = entry;
            }
            int remove = kept < cap ? 0 : kept - cap + 1;
            for (int i = 0; i < remove; ++i) owners[i].Delete(entries[i]);
            for (int i = remove; i < kept; ++i)
            {
                owners[i-remove] = owners[i];
                entries[i-remove] = entries[i];
            }
            tracked = kept - remove;
            owners[tracked] = text;
            entries[tracked++] = added;
        }

        public static bool SkipText(HUDText text)
        {
            if (text.mList.Count == 0) return true;
            Sample();
            return Reduced() && !hudDue;
        }

        public static void UpdatePanel(UIPanel panel)
        {
            if (Reduced())
            {
                Sample();
                // One clock only. A second frame-divisor gate can discard a
                // whole time bucket. Moving panels follow every high-FPS frame.
                if (!hudDue && panel.drawCalls.size != 0 && WemobaHudPerf.IsMovingPanel(panel)) return;
            }
            panel.UpdateSelf();
        }

        private static readonly Vector3 OffscreenHeadPos = new Vector3(-10000f, -10000f, 0f);

        public static void HeadPosition(UnitHeadInfo h)
        {
            if (HUDRoot.gameCamera == null) HUDRoot.gameCamera = Camera.main;
            Camera cam = HUDRoot.gameCamera;
            if (cam == null || h.attachedActor == null || h.attachedActor.sceneObj == null) return;
            bool wasVisible = h.bInRange;
            h.bInRange = false;
            if (h.attachedActor.sceneObj.activeSelf)
            {
                Vector3 p = cam.WorldToViewportPoint(h.attachedActor.behavior.actorMovement.GetTrans().position + h.heights.offset);
                h.bInRange = (cam.isOrthoGraphic || p.z > 0f) && p.x > -0.1f && p.x < 1.1f && p.y > -0.1f && p.y < 1.1f;
                if (h.bInRange)
                {
                    if (!wasVisible) h.progressBar.UpdateImmediate();
                    h.posInRange = h.uiCamera.ViewportToWorldPoint(p);
                    Transform parent = h.trans.parent;
                    Vector3 pos = parent == null ? h.posInRange : parent.InverseTransformPoint(h.posInRange);
                    pos.z = 0;
                    Sample();
                    if (wasVisible && !highRefresh && h.attachedActor.battleActor != null &&
                        h.attachedActor.battleActor.ActorType != 0 && (pos - h.trans.localPosition).sqrMagnitude <= 0.25f)
                    {
                        h.UpdateVisible();
                        return;
                    }
                    h.trans.localPosition = pos;
                    if (h.wordDialogTrans != null) h.wordDialogTrans.localPosition = pos + h.heights.offsetPoptext;
                    if (h.fastChatTrans != null) h.fastChatTrans.localPosition = pos + h.heights.offsetFastchat;
                }
            }
            // PopupTextEmitter attaches HUDText directly to the head, outside topHeadRoot.
            if (!h.bInRange && h.trans.localPosition.x > -9000f)
            {
                h.trans.localPosition = OffscreenHeadPos;
                if (h.wordDialogTrans != null) h.wordDialogTrans.localPosition = OffscreenHeadPos;
                if (h.fastChatTrans != null) h.fastChatTrans.localPosition = OffscreenHeadPos;
            }
            h.UpdateVisible();
        }

        // v55 only appends in Add2Cache, then clears both collections in DeInit.
        private static ResPoolForNc poolOwner;
        private static readonly List<PoolRes> pools = new List<PoolRes>(128);
        public static void ClearPools(ResPoolForNc owner)
        {
            if (object.ReferenceEquals(poolOwner, owner))
            {
                pools.Clear();
                poolOwner = null;
            }
        }

        public static void UpdatePools(ResPoolForNc owner)
        {
            int count = owner.poolKeys.Count;
            if (!object.ReferenceEquals(poolOwner, owner) || count < pools.Count)
            {
                pools.Clear();
                poolOwner = owner;
            }
            for (int i = pools.Count; i < count; ++i) pools.Add(owner.pool[owner.poolKeys[i]]);
            for (int i = 0; i < count; ++i) pools[i].Update();
        }
    }
}
