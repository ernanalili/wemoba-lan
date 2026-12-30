using System.Reflection;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    // Screen fractions belong only to local NGUI. Commands still go through the native input path.
    internal static partial class WemobaCustomHudLayout
    {
        const string Pref = "Wemoba.Hud.1.";
        const int ControlCount = 24;
        const int Stick = 0, Cancel = 12, Map = 13, Shop = 14, BuffBar = 17, ChatBtn = 18, FastChatBtn = 19,
            ScoreBar = 20, TargetBar = 21, SignalBtn = 22, VoiceBar = 23;
        // Slots 2, 3, 7 are disabled (legacy placeholder / unused 4th skill); keep 0..16 indices for PlayerPrefs compatibility.
        static readonly string[] Names = {
            "移动摇杆", "普通攻击", "补兵", "推塔", "1技能", "2技能", "大招", "4技能",
            "召唤师2", "召唤师1", "治疗", "回城", "取消施法", "小地图", "快捷商店", "选英雄", "选小怪",
            "Buff栏", "聊天", "快捷语", "战绩栏", "目标栏", "地图信号", "语音"
        };

        struct Setting
        {
            internal int x, y, size, alpha;
            internal bool Active { get { return size != 0; } }
        }

        sealed class Binding
        {
            internal Transform root;
            internal UIRect anchor;
            internal UIRect.AnchorUpdate update;
            internal UIAnchor uiAnchor;
            internal bool uiAnchorEnabled;
            internal Vector3 last, lastScale;
            internal Vector3 position, scale;
            internal Component[] widgets;
            internal float[] opacity, written;
            internal bool applied;
            int children;

            internal void Fade(int percent)
            {
                if (widgets == null || children != root.childCount)
                {
                    if (widgets == null && percent == 100) return;
                    children = root.childCount;
                    widgets = root.gameObject.GetComponentsInChildren(typeof(UIWidget), true);
                    opacity = new float[widgets.Length];
                    written = new float[widgets.Length];
                    for (int i = 0; i < widgets.Length; ++i) written[i] = -1f;
                }
                for (int i = 0; i < widgets.Length; ++i)
                {
                    UIWidget w = widgets[i] as UIWidget;
                    if (w == null) continue;
                    if (w.alpha != written[i]) opacity[i] = w.alpha;
                    written[i] = opacity[i] * percent * .01f;
                    if (w.alpha != written[i]) w.alpha = written[i];
                }
            }
        }

        static readonly Binding[] Nodes = new Binding[ControlCount];
        static readonly Setting[,] Layouts = new Setting[3, ControlCount];
        static int plan, mode, width, height, retry;
        static bool prefsLoaded;
        static Vector3 voiceCenter;
        static SkillListCtrl skills;
        static GamePlay game;
        static Camera cam;
        static MobaMiniMap map;
        static EasyJoystick joy;
        static float radius, touch, dead, normal;
        static Setting stickLayout;
        static bool resetStick;

        internal static bool CustomDownRow
        {
            get
            {
                for (int i = 8; i <= 11; ++i)
                    if (Nodes[i] != null && Nodes[i].applied) return true;
                return false;
            }
        }

        internal static bool CustomBuffBar
        {
            get { return Nodes[BuffBar] != null && Nodes[BuffBar].applied; }
        }

        static Vector2 response, view, offset, customOffset;
        static readonly FieldInfo AnchorField = typeof(EasyJoystick).GetField("anchorPosition",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly FieldInfo AidRingLocalPosField = typeof(AidSkillRecocgnize).GetField("aidLightRingLocalPos",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        // Multi-child containers whose root pivot is offset from their visual center in local NGUI space.
        static Vector3 VisualLocalOffset(int i)
        {
            if (i == 1) return new Vector3(9f, -9f, 0f);
            if (i == BuffBar) return new Vector3(41f, -165f, 0f);
            if (i == ScoreBar) return new Vector3(100f, 0f, 0f);
            if (i == TargetBar) return new Vector3(-30f, 0f, 0f);
            if (i == VoiceBar) return voiceCenter;
            return Vector3.zero;
        }

        static Vector3 VisualWorldPos(int i, Transform t)
        {
            Vector3 off = VisualLocalOffset(i);
            return off.sqrMagnitude > 0.01f ? t.TransformPoint(off) : t.position;
        }

        static void Preferences(bool save)
        {
            if (save) PlayerPrefs.SetInt(Pref, plan);
            else
            {
                plan = Mathf.Clamp(PlayerPrefs.GetInt(Pref, 0), 0, 2);
                prefsLoaded = true;
            }
            for (int p = 0; p < 3; ++p)
                for (int i = 0; i < ControlCount; ++i)
                {
                    string key = Pref + p + "." + i;
                    Setting a = Layouts[p, i];
                    if (save)
                    {
                        PlayerPrefs.SetInt(key, a.size);
                        PlayerPrefs.SetInt(key + "x", a.x);
                        PlayerPrefs.SetInt(key + "y", a.y);
                        PlayerPrefs.SetInt(key + "a", a.alpha);
                    }
                    else
                    {
                        a.size = PlayerPrefs.GetInt(key, 0);
                        if (a.size != 0) a.size = Mathf.Clamp(a.size, 60, 150);
                        a.alpha = Mathf.Clamp(PlayerPrefs.GetInt(key + "a", 100), 30, 100);
                        a.x = Mathf.Clamp(PlayerPrefs.GetInt(key + "x", 5000), 0, 10000);
                        a.y = Mathf.Clamp(PlayerPrefs.GetInt(key + "y", 5000), 0, 10000);
                        Layouts[p, i] = a;
                    }
                }
            if (save) PlayerPrefs.Save();
        }

        static void Bind(int id, GameObject go)
        {
            Binding b = Nodes[id];
            if (go == null) { Restore(id); Nodes[id] = null; return; }
            if (b != null && b.root == go.transform) return;
            Restore(id);
            b = new Binding();
            b.root = go.transform;
            b.anchor = go.GetComponent(typeof(UIRect)) as UIRect;
            if (b.anchor != null) b.update = b.anchor.updateAnchors;
            b.uiAnchor = go.GetComponent(typeof(UIAnchor)) as UIAnchor;
            if (b.uiAnchor != null) b.uiAnchorEnabled = b.uiAnchor.enabled;
            b.position = b.root.localPosition;
            b.scale = b.root.localScale;
            Nodes[id] = b;
        }

        internal static void BindVoiceBar(GameObject bar)
        {
            if (bar != null)
            {
                Transform mic = bar.transform.Find("YUYIN_Voice");
                Transform speaker = bar.transform.Find("YUYIN_Voice_Toggle");
                voiceCenter = mic != null && speaker != null
                    ? (mic.localPosition + speaker.localPosition) * .5f : Vector3.zero;
            }
            Bind(VoiceBar, bar);
        }

        static void DiscoverExtraHud()
        {
            // 17: Buff栏 (BuffListCtrl.BuffItemRoot)
            GameObject buffRoot = null;
            if (UIManager.Instance != null)
            {
                GameObject bl = UIManager.Instance.GetInterface("BuffList");
                if (bl != null)
                {
                    BuffListCtrl ctrl = bl.GetComponent(typeof(BuffListCtrl)) as BuffListCtrl;
                    if (ctrl != null && ctrl.BuffItemRoot != null) buffRoot = ctrl.BuffItemRoot;
                }
            }
            if (buffRoot == null)
            {
                BuffListCtrl ctrl = Object.FindObjectOfType(typeof(BuffListCtrl)) as BuffListCtrl;
                if (ctrl != null && ctrl.BuffItemRoot != null) buffRoot = ctrl.BuffItemRoot;
            }
            Bind(BuffBar, buffRoot);

            // 18/20/21: GamePlay Panel widgets (Chat/Switch, ScoreBoard, HeroTargetHead)
            Transform gpPanel = game != null ? game.transform.Find("Panel") : null;
            if (gpPanel != null)
            {
                Transform chatSw = gpPanel.Find("Chat/Switch");
                Bind(ChatBtn, chatSw != null ? chatSw.gameObject : null);
                Transform score = gpPanel.Find("ScoreBoard");
                Bind(ScoreBar, score != null ? score.gameObject : null);
                Transform target = gpPanel.Find("HeroTargetHead");
                Bind(TargetBar, target != null ? target.gameObject : null);
            }

            // 19: 快捷语 (active FastChat in 5v5 / 大乱斗)
            GameObject fcGo = null;
            Object[] fcs = Object.FindObjectsOfType(typeof(FastChat));
            if (fcs != null)
            {
                for (int i = 0; i < fcs.Length; i++)
                {
                    FastChat fc = fcs[i] as FastChat;
                    if (fc != null && fc.gameObject.activeInHierarchy) { fcGo = fc.gameObject; break; }
                }
            }
            Bind(FastChatBtn, fcGo);

            // 22: 地图信号 (MobaMiniMap.signalSel)
            Bind(SignalBtn, (map != null && map.signalSel != null && map.signalSel.activeInHierarchy) ? map.signalSel : null);
        }

        static void Discover()
        {
            if (game == null) game = Object.FindObjectOfType(typeof(GamePlay)) as GamePlay;
            if (skills == null) skills = Object.FindObjectOfType(typeof(SkillListCtrl)) as SkillListCtrl;
            if (map == null) map = Object.FindObjectOfType(typeof(MobaMiniMap)) as MobaMiniMap;
            BindVoiceBar(WemobaVoiceUi.BindHud(game != null ? game.transform.Find("Panel") : null, map));
            if (game == null || skills == null) return;
            cam = NGUITools.FindCameraForLayer(game.gameObject.layer);
            if (cam == null) return;
            if (!prefsLoaded) Preferences(false);

            UpDownLock pad = skills.UpDownLock == null ? null : skills.UpDownLock.GetComponent(typeof(UpDownLock)) as UpDownLock;
            if (pad != null)
            {
                Bind(1, pad.attack);
                bool alt = pad.BtnSelStyle2 != null && pad.BtnSelStyle2.activeInHierarchy;
                UIButton a = alt ? pad.selHeroBtn2 : pad.selHeroBtn;
                UIButton b = alt ? pad.selDogfaceBtn2 : pad.selDogfaceBtn;
                Bind(15, a != null ? a.gameObject : null);
                Bind(16, b != null ? b.gameObject : null);
            }
            if (skills.MiddleSkillContainer != null)
                for (int i = 0; i < skills.MiddleSkillContainer.Length && i < 3; i++)
                    Bind(4 + i, skills.MiddleSkillContainer[i]);
            if (skills.downSlots != null)
            {
                GameObject hp = skills.GetCommonSkillSlot(0), tp = skills.GetCommonSkillSlot(1);
                if ((Nodes[10] != null && hp != null && Nodes[10].root != hp.transform) ||
                    (Nodes[11] != null && tp != null && Nodes[11].root != tp.transform))
                    for (int i = 8; i <= 11; ++i) Bind(i, null);
                Bind(10, hp);
                Bind(11, tp);
                for (int i = 0; i < 2 && i < skills.downSlots.Length; i++)
                {
                    GameObject slot = skills.downSlots[i];
                    Bind(8 + i, slot != hp && slot != tp ? slot : null);
                }
            }
            Bind(Cancel, WemobaSkillCancelFix.CancelRoot);
            Transform t = map == null ? null : map.transform.Find("MiniMap");
            if (t != null) Bind(Map, t.gameObject);
            if (QuickShopCtrl.inst != null) Bind(Shop, QuickShopCtrl.inst.shopEntry);
            DiscoverExtraHud();

            if (joy == null)
            {
                EasyJoystick j = (HudInput.inst != null && HudInput.inst.easyJoystick != null)
                    ? HudInput.inst.easyJoystick
                    : (Object.FindObjectOfType(typeof(EasyJoystick)) as EasyJoystick);
                if (j == null || j.areaSprite == null) return;
                joy = j;
                resetStick = true;
                radius = j.ZoneRadius; touch = j.TouchSize; dead = j.deadZone;
                normal = j.normalOffset; offset = j.PositionOffset;
                response = j.restrictResponseArea; view = j.maxViewArea;
                Bind(Stick, j.gameObject);
                EasyJoystick.On_JoystickMoveStart += StartStick;
            }
        }

        static void StartStick(MovingJoystick move)
        {
            if (move.joystick == joy && Nodes[Stick] != null && Nodes[Stick].applied)
                joy.PositionOffset = customOffset + joy.PositionOffset;
        }

        static void PositionStick(Setting a)
        {
            if (joy == null || AnchorField == null) return;
            if (joy.GestureIndex >= 0) { resetStick = true; return; }
            if (!resetStick && a.Active && stickLayout.x == a.x && stickLayout.y == a.y &&
                stickLayout.size == a.size && joy.PositionOffset == customOffset) return;
            resetStick = false;
            stickLayout = a;
            float k = a.Active ? a.size * .01f : 1f;
            joy.normalOffset = a.Active ? 0f : normal;
            joy.deadZone = dead * k;
            joy.ZoneRadius = radius * k;
            joy.TouchSize = touch * k;
            joy.restrictResponseArea = response * k;
            joy.maxViewArea = view * k;
            joy.ComputeAnchor(joy.Anchor);
            if (!a.Active) { joy.PositionOffset = offset; return; }
            Vector2 center = new Vector2(VirtualScreen.width * a.x * .0001f, VirtualScreen.height * (10000 - a.y) * .0001f);
            customOffset = center - (Vector2)AnchorField.GetValue(joy);
            joy.PositionOffset = customOffset;
            AnchorField.SetValue(joy, center);
        }

        static void SyncMovedSkillAidRing(Transform skillRoot)
        {
            if (skillRoot == null || AidRingLocalPosField == null) return;
            AidSkillRecocgnize aid = skillRoot.GetComponentInChildren(typeof(AidSkillRecocgnize)) as AidSkillRecocgnize;
            if (aid == null || aid.aidLightRing == null || aid.GestureIndex >= 0) return;
            if (aid.aidLightRing.transform.localPosition != Vector3.zero)
            {
                aid.aidLightRing.transform.localPosition = Vector3.zero;
                AidRingLocalPosField.SetValue(aid, Vector2.zero);
            }
        }

        static void Restore(int id)
        {
            Binding b = Nodes[id];
            if (b == null || b.root == null || !b.applied) return;
            if (id == Stick) PositionStick(new Setting());
            else { b.root.localPosition = b.position; b.root.localScale = b.scale; }
            if (b.uiAnchor != null) b.uiAnchor.enabled = b.uiAnchorEnabled;
            if (b.anchor != null)
            {
                b.anchor.updateAnchors = b.update;
                if (b.anchor.isAnchored) b.anchor.UpdateAnchors();
            }
            b.Fade(100);
            b.applied = false;
        }

        internal static bool PlaceCancel(Transform t)
        {
            if (cam == null || Nodes[Cancel] == null || Nodes[Cancel].root != t || !Layouts[plan, Cancel].Active) return false;
            Apply(Cancel);
            return true;
        }

        static void Apply(int i)
        {
            if (i == 2 || i == 3 || i == 7) return;
            Binding b = Nodes[i];
            if (b == null || b.root == null) return;
            Setting a = Layouts[plan, i];
            if (!a.Active || (i == Map && map != null && map.GetScaleMapType() != 0)) { Restore(i); return; }
            if (i == Stick) PositionStick(a);
            else
            {
                if (!b.applied || b.root.localPosition != b.last) b.position = b.root.localPosition;
                if (!b.applied || b.root.localScale != b.lastScale) b.scale = b.root.localScale;
                if (b.uiAnchor != null && b.uiAnchor.enabled) b.uiAnchor.enabled = false;
                if (b.anchor != null) b.anchor.updateAnchors = UIRect.AnchorUpdate.OnEnable;

                // Apply scale BEFORE shifting position so VisualLocalOffset stays centered at any scale
                Vector3 scale = b.scale * (a.size * .01f);
                if (b.root.localScale != scale) b.root.localScale = scale;

                Vector3 curWorld = VisualWorldPos(i, b.root);
                Vector3 pt = cam.WorldToScreenPoint(curWorld);
                Vector3 target = new Vector3(width * a.x * .0001f, height * a.y * .0001f, pt.z);
                if ((pt - target).sqrMagnitude > .01f)
                {
                    Vector3 targetWorld = cam.ScreenToWorldPoint(target);
                    b.root.position += (targetWorld - curWorld);
                }
                if ((i >= 4 && i <= 6) || (i >= 8 && i <= 11)) SyncMovedSkillAidRing(b.root);
                b.last = b.root.localPosition;
                b.lastScale = scale;
            }
            b.applied = true;
            b.Fade(a.alpha);
        }

        internal static void Tick()
        {
            if (WemobaLanSession.IsReplayMode || !WemobaWildRiftTargeting.InBattle) return;
            int m = WemobaSkillCancelFix.ReadUiModeSafe();
            if (mode != m || width != Screen.width || height != Screen.height)
            {
                for (int i = 0; i < Nodes.Length; i++) { Restore(i); Nodes[i] = null; }
                EasyJoystick.On_JoystickMoveStart -= StartStick;
                joy = null;
                mode = m; width = Screen.width; height = Screen.height;
                retry = 0;
            }
            if (--retry <= 0)
            {
                Discover();
                retry = (game == null || skills == null || cam == null) ? 15 : 60;
            }
            if (cam == null || game == null || skills == null) return;
            for (int i = 0; i < Nodes.Length; i++) Apply(i);
            if (retry == 60) WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
            if (Editing)
            {
                if (ShouldAutoCloseBattleEditor())
                {
                    CloseEditor(false);
                    for (int i = 0; i < Nodes.Length; i++) Apply(i);
                    WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
                    return;
                }
                RefreshEditor();
            }
        }

        internal static void Reset()
        {
            for (int i = 0; i < Nodes.Length; ++i) { Restore(i); Nodes[i] = null; }
            EasyJoystick.On_JoystickMoveStart -= StartStick;
            if (editor != null) Object.Destroy(editor);
            for (int i = 0; i < HandleRoots.Length; ++i)
            {
                HandleRoots[i] = null; Handles[i] = null; HandleRims[i] = null; Captions[i] = null;
            }
            for (int i = 0; i < Tabs.Length; ++i) { Tabs[i] = null; TabBgs[i] = null; }
            title = sizeValLbl = alphaValLbl = moveToggleLbl = null;
            bar = null; outline = alphaKnob = sizeKnob = crossH = crossV = null;
            font = null; bitmap = null;
            editor = null;
            editorHost = null;
            editorCam = null;
            lobbyPreview = false;
            finger = int.MinValue;
            joy = null; game = null; skills = null; map = null; cam = null;
            prefsLoaded = false;
            retry = 0;
        }
    }
}
