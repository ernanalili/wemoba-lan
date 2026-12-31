using Moba;
using UnityEngine;

namespace WemobaLan
{
    // Never reparent bindings, hit targets or pooled points. UIPanel.OnInit adds a
    // kinematic body, so only attach to collider-free subtrees with no anchors.
    internal static class WemobaHudPerf
    {
        private static PingDelay _ping;
        private static MobaMiniMap _map;
        private static readonly UILabel[] Labels = new UILabel[3];
        private static readonly bool[] Changed = new bool[3];
        private static int _tier = -1, _probe, _attempts;

        private static UIPanel head, mapPanel, movingPanel;

        internal static bool IsMovingPanel(UIPanel panel)
        {
            return object.ReferenceEquals(panel, head) || object.ReferenceEquals(panel, mapPanel) ||
                   object.ReferenceEquals(panel, movingPanel) ||
                   (HUDRoot.inst != null && object.ReferenceEquals(panel, HUDRoot.inst.topheadchildPanel));
        }

        internal static void Reset()
        {
            WemobaBattlePerf.ResetHud();
            Style(false);
            for (int i = 0; i < Labels.Length; ++i) Labels[i] = null;
            _ping = null;
            _map = null;
            head = mapPanel = movingPanel = null;
            _tier = -1;
            _probe = _attempts = 0;
        }

        private static void Style(bool power)
        {
            for (int i = 0; i < Labels.Length; ++i)
            {
                UILabel label = Labels[i];
                if (label != null && power && label.effectStyle == UILabel.Effect.Outline)
                {
                    Changed[i] = true;
                    label.effectStyle = UILabel.Effect.Shadow;
                }
                if (!power)
                {
                    if (Changed[i] && label != null && label.effectStyle == UILabel.Effect.Shadow)
                        label.effectStyle = UILabel.Effect.Outline;
                    Changed[i] = false;
                }
            }
        }

        internal static void LayoutPvePings(GamePlayPVE gameplay)
        {
            if (gameplay == null) return;
            // PVEInfo and MobaInfo are visibility-bound alternatives. Instance only tracks the last Awake.
            Component[] pings = gameplay.gameObject.GetComponentsInChildren(typeof(PingDelay), true);
            for (int i = 0; i < pings.Length; ++i) NormalizePingLayout((PingDelay)pings[i]);
        }

        private static void NormalizePingLayout(PingDelay pd)
        {
            if (pd == null) return;
            Transform fps = pd.transform.Find("FPSPanel");
            if (pd.delayPanel == null || fps == null || pd.delaySprite == null || pd.delayTime == null || pd.fps == null) return;
            Transform caption = fps.Find("label");
            UILabel captionLabel = caption == null ? null : caption.GetComponent(typeof(UILabel)) as UILabel;
            if (captionLabel == null) return;
            Transform delay = pd.delayPanel.transform;
            bool reversed = delay.localPosition.x >= fps.localPosition.x;
            if (reversed)
            {
                // -92..-54, -48..-2, 4..30, 36..96. Both PVE parents have room to the right.
                fps.localPosition = new Vector3(-51f, 0f, 0f);
                delay.localPosition = new Vector3(17f, 0f, 0f);
                Transform info = pd.transform.parent;
                if (info != null && info.name == "PVEInfo")
                {
                    // In the 270px row the timer shares the baseline. Leave 6px before FPS.
                    Transform timer = info.Find("Sprite");
                    if (timer != null)
                    {
                        timer.localPosition = new Vector3(-97f, -1f, 0f);
                        UISprite timerBg = timer.GetComponent(typeof(UISprite)) as UISprite;
                        if (timerBg != null) timerBg.SetDimensions(72, 34);
                        Transform clockTr = timer.Find("Label");
                        UILabel clock = clockTr == null ? null : clockTr.GetComponent(typeof(UILabel)) as UILabel;
                        if (clock != null)
                        {
                            clock.overflowMethod = UILabel.Overflow.ShrinkContent;
                            clock.SetDimensions(68, 28);
                            clock.fontSize = 22;
                            clock.MarkAsChanged();
                        }
                    }
                }
            }
            else
            {
                // 618..646, 652..712, 718..762, 768..814. Split padding is 22 / 4 = 5.5.
                delay.localPosition = new Vector3(632f, 34f, 0f);
                fps.localPosition = new Vector3(765f, 34f, 0f);
            }
            UISprite icon = pd.delaySprite;
            icon.rawPivot = UIWidget.Pivot.Center;
            icon.transform.localScale = Vector3.one;
            icon.transform.localPosition = Vector3.zero;
            icon.SetDimensions(reversed ? 26 : 28, reversed ? 22 : 24);
            icon.MarkAsChanged();
            AlignPingLabel(pd.delayTime, reversed ? 19f : 20f, 60, false);
            AlignPingLabel(captionLabel, -3f, reversed ? 38 : 44, true);
            AlignPingLabel(pd.fps, 3f, 46, false);
        }

        private static void AlignPingLabel(UILabel label, float x, int width, bool right)
        {
            label.rawPivot = right ? UIWidget.Pivot.Right : UIWidget.Pivot.Left;
            label.alignment = right ? NGUIText.Alignment.Right : NGUIText.Alignment.Left;
            label.transform.localPosition = new Vector3(x, 0f, 0f);
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.SetDimensions(width, 22);
            label.fontSize = 16;
            label.MarkAsChanged();
        }

        internal static void Tick(int pic)
        {
            if (head == null && HUDRoot.inst != null)
                head = HUDRoot.inst.GetComponent(typeof(UIPanel)) as UIPanel;
            PingDelay pd = PingDelay.Instance;
            if (!object.ReferenceEquals(pd, _ping) && pd != null && pd.fps != null && pd.fps.panel != null)
            {
                Style(false);
                _ping = pd;
                _tier = -1;
                Labels[0] = pd.fps;
                Labels[1] = pd.delayTime;
                Transform info = pd.transform.parent;
                if (info != null && info.name == "Info") NormalizePingLayout(pd);
                Transform timer = info == null ? null : info.Find("BattleTime/time");
                Labels[2] = timer == null ? null : timer.GetComponent(typeof(UILabel)) as UILabel;
                UIPanel panel = pd.fps.panel;
                if (panel.depth == 500 && info != null && info.name == "Info" && info.parent == panel.transform)
                {
                    Component[] widgets = panel.gameObject.GetComponentsInChildren(typeof(UIWidget), true);
                    for (int i = 0; i < Labels.Length; ++i)
                    {
                        UILabel label = Labels[i];
                        if (label == null || label.panel != panel || label.transform.childCount != 0 ||
                            !label.transform.IsChildOf(info) || label.isAnchored) continue;
                        // Install top-down so an earlier split never obstructs a lower label.
                        TrySplit(panel, label.transform, widgets, 503 - i, false);
                    }
                }
            }
            if (_tier != pic)
            {
                Style(pic == 2);
                _tier = pic;
            }
            if (_map != null)
            {
                WemobaBattleMapTheme.SyncMiniMap(_map.mapUITexture);
                return;
            }
            if (_attempts >= 10 || Time.frameCount < _probe) return;
            _probe = Time.frameCount + 60;
            ++_attempts;
            MobaMiniMap map = UnityEngine.Object.FindObjectOfType(typeof(MobaMiniMap)) as MobaMiniMap;
            if (map == null || map.root == null || map.mapUITexture == null || map.mapUITexture.panel == null) return;
            UIPanel source = map.mapUITexture.panel;
            _map = map;
            WemobaBattleMapTheme.SyncMiniMap(map.mapUITexture);
            if (source.depth == 121) mapPanel = source;
            // MobaMiniMap.FetchAndCreateRes uses root. The stock StartAt panel also
            // has higher signal widgets. Only an isolated automatic variant is safe.
            if (source.renderQueue != UIPanel.RenderQueue.Automatic || source.depth != 121 ||
                map.root == source.transform || map.root == map.mapUITexture.transform ||
                map.mapUITexture.transform.IsChildOf(map.root) || !map.root.IsChildOf(source.transform)) return;
            Component[] all = source.gameObject.GetComponentsInChildren(typeof(UIWidget), true);
            TrySplit(source, map.root, all, 122, true);
        }

        private static Vector4 Bounds(UIWidget widget)
        {
            Vector3[] corners = widget.worldCorners;
            Vector4 bounds = new Vector4(corners[0].x, corners[0].y, corners[0].x, corners[0].y);
            for (int i = 1; i < 4; ++i)
            {
                bounds.x = Mathf.Min(bounds.x, corners[i].x);
                bounds.y = Mathf.Min(bounds.y, corners[i].y);
                bounds.z = Mathf.Max(bounds.z, corners[i].x);
                bounds.w = Mathf.Max(bounds.w, corners[i].y);
            }
            return bounds;
        }

        private static bool Overlaps(UIWidget a, UIWidget b)
        {
            Vector4 x = Bounds(a), y = Bounds(b);
            if (x.x >= x.z || x.y >= x.w || y.x >= y.z || y.y >= y.w) return true;
            float pad = (x.w - x.y) * 0.25f;
            return x.x <= y.z + pad && x.z + pad >= y.x && x.y <= y.w + pad && x.w + pad >= y.y;
        }

        private static void TrySplit(UIPanel source, Transform node, Component[] all, int depth, bool moving)
        {
            if (source.hasCumulativeClipping || source.clipping != UIDrawCall.Clipping.None ||
                source.renderQueue != UIPanel.RenderQueue.Automatic || node.gameObject.layer != source.gameObject.layer ||
                !node.gameObject.activeInHierarchy || UIPanel.Find(node) != source ||
                node.gameObject.GetComponentsInChildren(typeof(Collider), true).Length != 0 ||
                node.gameObject.GetComponentsInChildren(typeof(UIPanel), true).Length != 0) return;
            for (int i = 0; i < UIPanel.list.size; ++i)
            {
                UIPanel other = UIPanel.list.buffer[i];
                if (other != source && other.depth >= source.depth && other.depth <= depth) return;
            }
            Component[] children = node.gameObject.GetComponentsInChildren(typeof(UIWidget), true);
            if (children.Length == 0 || (!moving && children.Length != 1)) return;
            int minDepth = moving ? 30 : int.MaxValue;
            for (int i = 0; i < children.Length; ++i)
            {
                UIWidget child = children[i] as UIWidget;
                if (child == null || child.isAnchored || child.gameObject.layer != source.gameObject.layer ||
                    (child.panel != null && child.panel != source)) return;
                if (child.depth < minDepth) minDepth = child.depth;
            }
            for (int i = 0; i < all.Length; ++i)
            {
                UIWidget w = all[i] as UIWidget;
                if (w == null || w.depth < minDepth || w.transform == node || w.transform.IsChildOf(node) ||
                    UIPanel.Find(w.transform) != source) continue;
                // Moving indicators may cross any overlay, including the signal wheel.
                if (moving || Overlaps((UIWidget)children[0], w)) return;
            }
            UIPanel panel = node.gameObject.AddComponent(typeof(UIPanel)) as UIPanel;
            if (panel == null) return;
            panel.depth = depth;
            if (moving) movingPanel = panel;
            for (int i = 0; i < children.Length; ++i)
                ((UIWidget)children[i]).ParentHasChanged();
            source.RebuildAllDrawCalls();
        }
    }
}
