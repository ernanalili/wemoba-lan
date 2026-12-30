using System;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    internal static partial class WemobaCustomHudLayout
    {
        const int EditorPanelDepth = 9200;
        const int ToolbarPanelDepth = 9240;

        static readonly Color PanelGlass = new Color(.04f, .09f, .15f, .95f);
        static readonly Color PanelBorder = new Color(.84f, .68f, .32f, .86f);
        static readonly Color BtnNormal = new Color(.10f, .20f, .31f, .94f);
        static readonly Color BtnActive = new Color(.64f, .46f, .12f, .98f);
        static readonly Color Gold = new Color(.99f, .82f, .38f, 1f);
        static readonly Color CyanRim = new Color(.44f, .80f, .98f, .86f);
        static readonly Color CancelRed = new Color(.54f, .15f, .15f, .96f);
        static readonly Color SaveGreen = new Color(.13f, .48f, .27f, .96f);

        // CRITICAL: Never reference Names.Length here — mcs compiles Editor.cs before Layout.cs!
        static readonly UITexture[] Handles = new UITexture[ControlCount];
        static readonly UITexture[] HandleRims = new UITexture[ControlCount];
        static readonly UILabel[] Captions = new UILabel[ControlCount];
        static readonly UITexture[] TabBgs = new UITexture[3];
        static readonly UILabel[] Tabs = new UILabel[3];

        // Exact 1:1 native in-battle HUD normalized coords (0..10000, X left->right, Y bottom->top)
        // verified from HUDContainer_SkillListCtrl.json & live 20:9 gameplay screenshot:
        // 0:摇杆, 1:普攻, 2/3:disabled, 4:1技能(Skill01 top), 5:2技能(Skill02 mid), 6:大招(Skill03 left), 7:disabled,
        // 8:召唤2(Slot01), 9:召唤1(Slot02), 10:治疗(Slot03), 11:回城(Slot04), 12:取消, 13:小地图, 14:商店, 15:选英雄, 16:选小怪
        static readonly int[] DefX = { 1450, 8620, 0, 0, 8650, 7960, 7520, 0, 6850, 6250, 5650, 5050, 9380, 950, 9150, 9220, 7980 };
        static readonly int[] DefY = { 2600, 2150, 0, 0, 4550, 3560, 1980, 0, 1050, 1050, 1050, 1050, 7150, 7850, 9000, 3580, 780 };
        static readonly int[] DefW = { 148, 112, 0, 0, 84, 84, 84, 0, 64, 64, 64, 64, 78, 148, 72, 62, 62 };
        static readonly int[] DefH = { 148, 112, 0, 0, 84, 84, 84, 0, 64, 64, 64, 64, 78, 148, 68, 62, 62 };
        static readonly string[] ShortCaptions = { "", "普攻", "", "", "1技能", "2技能", "大招", "",
            "召唤2", "召唤1", "治疗", "回城", "取消", "小地图", "商店", "英雄", "小怪" };

        static GameObject editor, bar;
        static Camera editorCam;
        static GameObject editorHost;
        static bool lobbyPreview;
        static Font font;
        static UIFont bitmap;
        static UILabel title, sizeValLbl, alphaValLbl, moveToggleLbl;
        static UITexture sizeKnob, alphaKnob, outline, crossH, crossV;
        static int selected, finger, lastId, lastSize, lastAlpha;
        static Vector2 grab;
        static bool bottom;
        static float openedAt;
        internal static bool Editing { get { return editor != null; } }

        static bool IsDisabledSlot(int i) { return i < 0 || i >= ControlCount || i == 2 || i == 3 || i == 7; }
        static bool IsRectControl(int i) { return i == Map || i == 14; }

        static GameObject Panel(GameObject host, string name, int depth)
        {
            GameObject g = new GameObject(name);
            g.layer = host.layer;
            g.transform.parent = host.transform;
            g.transform.localScale = Vector3.one;
            g.transform.localPosition = Vector3.zero;
            g.transform.localRotation = Quaternion.identity;
            ((UIPanel)g.AddComponent(typeof(UIPanel))).depth = depth;
            return g;
        }

        static UITexture MakeTexWidget(GameObject parent, string name, float x, float y, int w, int h,
            Texture2D tex, Color color, int depth, bool hit)
        {
            GameObject go = new GameObject(name);
            go.layer = parent.layer;
            go.transform.parent = parent.transform;
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            UITexture ut = go.AddComponent(typeof(UITexture)) as UITexture;
            ut.mainTexture = tex;
            ut.shader = Shader.Find("Unlit/Transparent Colored");
            ut.width = w;
            ut.height = h;
            ut.color = color;
            ut.depth = depth;
            if (hit)
            {
                BoxCollider col = go.AddComponent(typeof(BoxCollider)) as BoxCollider;
                col.size = new Vector3((float)w, (float)h, 2f);
            }
            return ut;
        }

        static UITexture Rect(GameObject parent, string name, float x, float y, int w, int h, Color color, int depth, bool hit)
        {
            UITexture r = WemobaPracticeSandbox.CreateSolidRect(parent, name, x, y, w, h, color, depth, parent.layer);
            if (hit) ((BoxCollider)r.gameObject.AddComponent(typeof(BoxCollider))).size = new Vector3(w, h, 2f);
            return r;
        }

        static UILabel Label(GameObject parent, string text, int w, int fontSize, int depth)
        {
            return WemobaPracticeSandbox.CreateHudLabel(parent, "Title", 0, 0, w, 30, fontSize, text, Color.white, depth,
                parent.layer, font, bitmap, NGUIText.Alignment.Center);
        }

        static UILabel RoundButton(GameObject parent, string name, string text, int x, int y, int w, int h,
            Color bg, UIEventListener.VoidDelegate action, out UITexture bgTex)
        {
            bgTex = MakeTexWidget(parent, name, x, y, w, h, WemobaCustomHudArt.RoundedRect, bg, 42, true);
            MakeTexWidget(bgTex.gameObject, "Rim", 0, 0, w, h, WemobaCustomHudArt.RoundedFrame,
                new Color(.62f, .76f, .92f, .35f), 43, false);
            UIEventListener.Get(bgTex.gameObject).onClick = action;
            return Label(bgTex.gameObject, text, w - 6, 16, 44);
        }

        static UITexture Slider(string name, int x)
        {
            UITexture track = MakeTexWidget(bar, name, x, -30, 174, 34, WemobaCustomHudArt.RoundedRect,
                new Color(.07f, .15f, .24f, .92f), 42, true);
            UIEventListener e = UIEventListener.Get(track.gameObject);
            e.onPress = Press;
            e.onDrag = Drag;
            Rect(track.gameObject, "Rail", 0, 0, 148, 4, new Color(.78f, .86f, .96f, .85f), 43, false);
            return MakeTexWidget(track.gameObject, "Thumb", 0, 0, 22, 22, WemobaCustomHudArt.CircleDisc, Gold, 44, false);
        }

        static bool ShouldAutoCloseBattleEditor()
        {
            if (Input.GetKeyDown(KeyCode.Escape)) return true;
            if (Time.realtimeSinceStartup - openedAt > 0.35f && UIManager.Instance != null)
            {
                GameObject setup = UIManager.Instance.GetInterface("pvpSetUp");
                if (setup != null && setup.activeInHierarchy) return true;
            }
            return false;
        }

        internal static void Open(GameObject go)
        {
            if (Editing || WemobaLanSession.IsReplayMode || !WemobaWildRiftTargeting.InBattle) return;
            retry = 0;
            Tick();
            if (cam == null || game == null || skills == null) return;
            WemobaPracticeSandbox.HarvestHudFont(game, out font, out bitmap);
            UIManager.Instance.DisableInterface("pvpSetUp");
            GameObject setup = UIManager.Instance.GetInterface("pvpSetUp");
            if (setup != null) setup.SetActive(false);
            Messenger.Broadcast("PVPSettingOK");
            LanHooks.ClearHoldNormalAttackState();
            WemobaInputBuffer.Clear("hud");
            if (joy != null && joy.GestureIndex >= 0) joy.StopMove();
            WemobaSkillCancelFix.CancelEditorGestures();
            if (Nodes[Cancel] != null && Nodes[Cancel].root != null) Nodes[Cancel].root.gameObject.SetActive(true);
            UIRoot uiRoot = LanHooks.FindParentUIRoot(game.transform);
            lobbyPreview = false;
            editorHost = uiRoot != null ? uiRoot.gameObject : game.gameObject;
            editorCam = NGUITools.FindCameraForLayer(editorHost.layer) ?? cam;
            OpenEditorUi(EditorPanelDepth);
        }

        internal static void OpenFromLobby(GameObject anchor)
        {
            if (Editing) return;
            try
            {
                UIRoot uiRoot = anchor != null ? WemobaLanNativeRoomUI.FindParentUIRoot(anchor.transform) : null;
                if (uiRoot == null) uiRoot = UnityEngine.Object.FindObjectOfType(typeof(UIRoot)) as UIRoot;
                if (uiRoot == null) return;
                Camera c = NGUITools.FindCameraForLayer(uiRoot.gameObject.layer);
                if (c == null) return;
                WemobaHomeThemeDrawer.HarvestFont(uiRoot.gameObject);
                WemobaHomeThemeDrawer.EnsureWhiteTex();
                UILabel anyLbl = uiRoot.GetComponentInChildren(typeof(UILabel)) as UILabel;
                if (anyLbl != null) { font = anyLbl.trueTypeFont; bitmap = anyLbl.bitmapFont; }
                Preferences(false);
                width = Screen.width > 0 ? Screen.width : 1920;
                height = Screen.height > 0 ? Screen.height : 1080;
                lobbyPreview = true;
                editorHost = uiRoot.gameObject;
                editorCam = c;
                OpenEditorUi(EditorPanelDepth);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCustomHud] OpenFromLobby failed: " + ex.Message);
            }
        }

        internal static void TickLobbyEditor()
        {
            if (!lobbyPreview || editor == null) return;
            if (Input.GetKeyDown(KeyCode.Escape) ||
                !string.Equals(Application.loadedLevelName, "mainmenu", StringComparison.OrdinalIgnoreCase) ||
                WemobaLanSession.IsOnlineGame)
            {
                CloseEditor(false);
                return;
            }
            width = Screen.width > 0 ? Screen.width : width;
            height = Screen.height > 0 ? Screen.height : height;
            RefreshEditor();
        }

        static Color PreviewDiscColor(int i)
        {
            if (i == Stick) return new Color(.65f, .82f, .96f, .92f);
            if (i == 1 || i == 15 || i == 16) return new Color(.22f, .17f, .08f, .90f);
            if (i == 6) return new Color(.22f, .16f, .10f, .90f);
            if (i == Cancel) return new Color(.26f, .07f, .08f, .90f);
            if (i == Map) return Color.white;
            if (i == 14) return new Color(.18f, .15f, .08f, .92f);
            return new Color(.07f, .16f, .24f, .90f);
        }

        static Color PreviewRimColor(int i)
        {
            if (i == 1 || i == 6 || i == 14 || i == 15 || i == 16) return new Color(.94f, .76f, .34f, .92f);
            if (i == Cancel) return new Color(.95f, .32f, .30f, .94f);
            if (i == 10) return new Color(.36f, .88f, .54f, .88f);
            if (i == 11) return new Color(.38f, .80f, 1.0f, .88f);
            if (i == 8 || i == 9) return new Color(.95f, .74f, .32f, .88f);
            return CyanRim;
        }

        static void OpenEditorUi(int depth)
        {
            WemobaCustomHudArt.Ensure();
            lastId = -1;
            finger = int.MinValue;
            bottom = false;
            openedAt = Time.realtimeSinceStartup;
            selected = FirstAvailableControl();
            editor = Panel(editorHost, "HudEditor", depth);

            // In-battle: subtle dark scrim so live native icons remain 100% visible.
            // Lobby preview: clean deep tactical backdrop hiding settings text behind.
            Color bgTint = lobbyPreview ? new Color(.03f, .07f, .12f, .96f) : new Color(.01f, .03f, .06f, .26f);
            Rect(editor, "Shield", 0, 0, 6000, 4000, bgTint, 1, true);

            // Wild Rift style thin alignment guide crosshairs for the selected control
            Color guideCol = new Color(.98f, .82f, .38f, .24f);
            crossH = Rect(editor, "CrossH", 0, 0, 4000, 2, guideCol, 3, false);
            crossV = Rect(editor, "CrossV", 0, 0, 2, 2400, guideCol, 3, false);

            if (lobbyPreview)
            {
                UILabel hint = Label(editor, "原版默认布局预览 · 拖动按键调整位置，点击顶部调节大小/透明度，保存后全模式生效", 840, 17, 3);
                hint.color = new Color(.78f, .88f, .98f, .72f);
                hint.transform.localPosition = new Vector3(0f, 68f, 0f);
            }

            outline = MakeTexWidget(editor, "Selection", 0, 0, 96, 96, WemobaCustomHudArt.DoubleRing, Gold, 12, false);

            for (int i = 0; i < ControlCount; i++)
            {
                if (IsDisabledSlot(i)) { Handles[i] = null; HandleRims[i] = null; Captions[i] = null; continue; }
                int w = DefW[i];
                int h = DefH[i];
                Texture2D bodyTex = (i == Stick && lobbyPreview) ? WemobaCustomHudArt.JoystickPad
                    : (i == Map && lobbyPreview) ? WemobaCustomHudArt.MiniMapPreview
                    : (IsRectControl(i) ? WemobaCustomHudArt.RoundedRect : WemobaCustomHudArt.CircleDisc);
                Color bodyCol = lobbyPreview ? PreviewDiscColor(i) : new Color(.14f, .32f, .48f, .08f);
                UITexture handle = MakeTexWidget(editor, Names[i], 0, 0, w, h, bodyTex, bodyCol, 5, true);
                Handles[i] = handle;

                if (i == Stick && lobbyPreview)
                {
                    MakeTexWidget(handle.gameObject, "Thumb", 0, 0, 56, 56,
                        WemobaCustomHudArt.JoystickThumb, new Color(.92f, .96f, 1f, .92f), 6, false);
                }

                Texture2D rimTex = IsRectControl(i) ? WemobaCustomHudArt.RoundedFrame : WemobaCustomHudArt.CircleRing;
                Color rimCol = lobbyPreview ? PreviewRimColor(i) : new Color(.62f, .86f, 1f, .72f);
                UITexture rim = MakeTexWidget(handle.gameObject, "Rim", 0, 0, w, h, rimTex, rimCol, 6, false);
                HandleRims[i] = rim;

                string cap = ShortCaptions[i];
                if (lobbyPreview && cap.Length > 0)
                {
                    UILabel lbl = Label(handle.gameObject, cap, Mathf.Max(56, w - 4), i == 1 ? 20 : 16, 7);
                    lbl.color = (i == 1 || i == 6 || i == 14) ? new Color(1f, .94f, .76f, 1f) : new Color(.94f, .97f, 1f, .96f);
                    if (i == Map) lbl.transform.localPosition = new Vector3(0f, -48f, 0f);
                    Captions[i] = lbl;
                }
                else
                {
                    Captions[i] = null;
                }

                UIEventListener e = UIEventListener.Get(handle.gameObject);
                e.onPress = Press;
                e.onDrag = Drag;
            }

            // Wild Rift style compact rounded floating toolbar
            GameObject toolbarPanel = Panel(editor, "ToolsPanel", ToolbarPanelDepth);
            UITexture barTex = MakeTexWidget(toolbarPanel, "Tools", 0, 0, 886, 122, WemobaCustomHudArt.RoundedRect, PanelGlass, 40, true);
            MakeTexWidget(barTex.gameObject, "ToolsRim", 0, 0, 886, 122, WemobaCustomHudArt.RoundedFrame, PanelBorder, 41, false);
            bar = barTex.gameObject;

            UITexture unusedBg;
            for (int i = 0; i < 3; i++)
                Tabs[i] = RoundButton(bar, "方案" + (i + 1), "方案" + (i + 1), -396 + i * 74, 29, 68, 38, BtnNormal, Click, out TabBgs[i]);

            title = RoundButton(bar, "CurCtrl", "", -120, 29, 174, 38, new Color(.08f, .16f, .26f, .95f), NextControl, out unusedBg);
            title.color = Gold;

            moveToggleLbl = RoundButton(bar, "上下移", "移至底部", 22, 29, 86, 38, BtnNormal, Click, out unusedBg);
            RoundButton(bar, "重置此键", "重置此键", 116, 29, 86, 38, BtnNormal, Click, out unusedBg);
            RoundButton(bar, "恢复默认", "全部默认", 210, 29, 86, 38, BtnNormal, Click, out unusedBg);
            RoundButton(bar, "放弃", "放弃", 297, 29, 72, 38, CancelRed, Click, out unusedBg);
            RoundButton(bar, "保存生效", "保存生效", 386, 29, 90, 38, SaveGreen, Click, out unusedBg);

            Label(bar, "大小", 44, 16, 42).transform.localPosition = new Vector3(-406, -30, 0);
            sizeKnob = Slider("Size", -292);
            sizeValLbl = Label(bar, "100%", 54, 16, 42);
            sizeValLbl.color = Gold;
            sizeValLbl.transform.localPosition = new Vector3(-174, -30, 0);

            Label(bar, "透明", 44, 16, 42).transform.localPosition = new Vector3(-118, -30, 0);
            alphaKnob = Slider("Alpha", -4);
            alphaValLbl = Label(bar, "100%", 54, 16, 42);
            alphaValLbl.color = Gold;
            alphaValLbl.transform.localPosition = new Vector3(114, -30, 0);

            string[] arrowKeys = { "左", "右", "上", "下" };
            string[] arrowSyms = { "←", "→", "↑", "↓" };
            for (int i = 0; i < 4; i++)
                RoundButton(bar, arrowKeys[i], arrowSyms[i], 190 + i * 66, -30, 58, 36, BtnNormal, Click, out unusedBg);

            RefreshEditor();
        }

        static int FirstAvailableControl()
        {
            if (ControlAvailable(4)) return 4;
            if (ControlAvailable(1)) return 1;
            for (int i = 0; i < ControlCount; i++)
                if (ControlAvailable(i)) return i;
            return 1;
        }

        static Vector2 Center(int i)
        {
            Setting a = Layouts[plan, i];
            if (a.Active) return new Vector2(width * a.x * .0001f, height * a.y * .0001f);
            if (lobbyPreview)
            {
                int fx = DefX[i];
                int fy = DefY[i];
                // Denglong layout shifts Cancel/Shop slightly inward without flipping left/right hands
                if (WemobaSkillCancelFix.ReadUiModeSafe() == 1 && i == Cancel) { fx = 8820; fy = 6650; }
                return new Vector2(width * fx * .0001f, height * fy * .0001f);
            }
            Transform t = (i == Stick && joy != null && joy.areaSprite != null) ? joy.areaSprite.transform : Nodes[i].root;
            return editorCam.WorldToScreenPoint(t.position);
        }

        static void NextControl(GameObject go)
        {
            for (int i = 1; i <= ControlCount; ++i)
            {
                int id = (selected + i) % ControlCount;
                if (Handles[id] == null || !Handles[id].gameObject.activeSelf) continue;
                selected = id;
                RefreshEditor();
                return;
            }
        }

        static bool ControlAvailable(int i)
        {
            if (IsDisabledSlot(i)) return false;
            if (lobbyPreview) return true;
            if (i == Stick) return joy != null && joy.areaSprite != null && Nodes[Stick] != null && Nodes[Stick].root != null;
            Binding b = Nodes[i];
            return b != null && b.root != null && (i == Cancel || b.root.gameObject.activeInHierarchy);
        }

        static void RefreshEditor()
        {
            if (editor == null || editorHost == null || editorCam == null) return;
            if (finger != int.MinValue && Input.touchCount == 0 && !Input.GetMouseButton(0))
                finger = int.MinValue;
            if (!ControlAvailable(selected)) selected = FirstAvailableControl();
            float unit = UIRoot.GetPixelSizeAdjustment(editorHost);
            float scale = Mathf.Min(1f, width * unit / 910f);
            bar.transform.localScale = Vector3.one * scale;
            bar.transform.localPosition = Vector3.up * ((bottom ? -1 : 1) * (height * unit * .5f - 66 * scale));
            if (moveToggleLbl != null) moveToggleLbl.text = bottom ? "移至顶部" : "移至底部";

            for (int i = 0; i < ControlCount; i++)
            {
                UITexture r = Handles[i];
                if (r == null) continue;
                bool available = ControlAvailable(i);
                if (r.gameObject.activeSelf != available) r.gameObject.SetActive(available);
                if (!available) continue;

                Setting a = Layouts[plan, i];
                float k = a.Active ? a.size * .01f : 1f;
                float al = a.Active ? a.alpha * .01f : 1f;
                r.transform.localScale = Vector3.one * k;
                Vector2 pos = Center(i);
                Vector3 pt = editorCam.WorldToScreenPoint(r.transform.position);
                float halfW = (r.width * k * .5f) / unit;
                float halfH = (r.height * k * .5f) / unit;
                pt.x = Mathf.Clamp(pos.x, halfW, width - halfW);
                pt.y = Mathf.Clamp(pos.y, halfH, height - halfH);
                r.transform.position = editorCam.ScreenToWorldPoint(pt);

                bool isSel = (i == selected);
                if (lobbyPreview)
                {
                    Color bc = PreviewDiscColor(i);
                    r.color = new Color(bc.r, bc.g, bc.b, bc.a * al);
                    if (HandleRims[i] != null)
                    {
                        Color rc = isSel ? Gold : PreviewRimColor(i);
                        HandleRims[i].color = new Color(rc.r, rc.g, rc.b, rc.a * (isSel ? 1f : al));
                    }
                }
                else
                {
                    // In-battle: keep center transparent so native skill/attack icons stay crisp & unobstructed
                    r.color = isSel ? new Color(.98f, .78f, .24f, .16f) : new Color(.22f, .52f, .76f, .06f);
                    if (HandleRims[i] != null)
                        HandleRims[i].color = isSel ? Gold : new Color(.64f, .86f, 1f, .74f);
                }

                r.depth = isSel ? 9 : 5;
                if (HandleRims[i] != null) HandleRims[i].depth = r.depth + 1;
                if (Captions[i] != null) Captions[i].depth = r.depth + 2;

                if (isSel)
                {
                    outline.mainTexture = IsRectControl(i) ? WemobaCustomHudArt.RoundedFrame : WemobaCustomHudArt.DoubleRing;
                    outline.transform.position = r.transform.position;
                    outline.width = r.width + 14;
                    outline.height = r.height + 14;
                    outline.transform.localScale = r.transform.localScale;
                    if (crossH != null) crossH.transform.position = r.transform.position;
                    if (crossV != null) crossV.transform.position = r.transform.position;
                }
            }

            bool showOutline = selected >= 0 && selected < ControlCount && Handles[selected] != null && Handles[selected].gameObject.activeSelf;
            if (outline.gameObject.activeSelf != showOutline) outline.gameObject.SetActive(showOutline);
            if (crossH != null && crossH.gameObject.activeSelf != showOutline) crossH.gameObject.SetActive(showOutline);
            if (crossV != null && crossV.gameObject.activeSelf != showOutline) crossV.gameObject.SetActive(showOutline);

            for (int i = 0; i < 3; i++)
            {
                if (Tabs[i] != null) Tabs[i].color = i == plan ? Color.white : new Color(.78f, .86f, .96f, .90f);
                if (TabBgs[i] != null) TabBgs[i].color = i == plan ? BtnActive : BtnNormal;
            }

            Setting cur = Layouts[plan, selected];
            int s = cur.Active ? cur.size : 100, v = cur.Active ? cur.alpha : 100;
            if (lastId != selected || lastSize != s || lastAlpha != v || title.text.Length == 0)
            {
                lastId = selected; lastSize = s; lastAlpha = v;
                title.text = Names[selected] + " ▾";
                if (sizeValLbl != null) sizeValLbl.text = s + "%";
                if (alphaValLbl != null) alphaValLbl.text = v + "%";
            }
            sizeKnob.transform.localPosition = Vector3.right * ((s - 60) * 148f / 90f - 74f);
            alphaKnob.transform.localPosition = Vector3.right * ((v - 30) * 148f / 70f - 74f);
        }

        static void Change(Vector2 pos, int size, int alpha)
        {
            if (!ControlAvailable(selected)) return;
            Setting a = Layouts[plan, selected];
            if (!a.Active) a.size = a.alpha = 100;
            if (size > 0) a.size = size;
            if (alpha > 0) a.alpha = alpha;
            float baseRad = selected == Stick ? (lobbyPreview ? 74f : Mathf.Max(48f, radius)) : (DefW[selected] * .5f);
            float pad = baseRad * a.size * .01f / UIRoot.GetPixelSizeAdjustment(editorHost);
            a.x = Mathf.RoundToInt(10000f * Mathf.Clamp(pos.x, pad, width - pad) / width);
            a.y = Mathf.RoundToInt(10000f * Mathf.Clamp(pos.y, pad, height - pad) / height);
            Layouts[plan, selected] = a;
            if (!lobbyPreview)
            {
                Apply(selected);
                WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
            }
            RefreshEditor();
        }

        static void Press(GameObject go, bool down)
        {
            if (!down)
            {
                if (finger == UICamera.currentTouchID) finger = int.MinValue;
                return;
            }
            finger = UICamera.currentTouchID;
            for (int i = 0; i < Handles.Length; i++)
                if (Handles[i] != null && Handles[i].gameObject == go)
                {
                    selected = i;
                    grab = Center(i) - UICamera.currentTouch.pos;
                    RefreshEditor();
                    return;
                }
            Drag(go, Vector2.zero);
        }

        static void Drag(GameObject go, Vector2 delta)
        {
            if (finger != UICamera.currentTouchID || !ControlAvailable(selected) || editorCam == null) return;
            Vector2 pos = UICamera.currentTouch.pos;
            if (go.name == "Size" || go.name == "Alpha")
            {
                Vector3 pt = editorCam.WorldToScreenPoint(go.transform.position);
                pt.x = pos.x;
                float value = Mathf.Clamp01(.5f + go.transform.InverseTransformPoint(editorCam.ScreenToWorldPoint(pt)).x / 148f);
                bool size = go.name == "Size";
                Change(Center(selected), size ? 60 + Mathf.RoundToInt(value * 90) : 0, size ? 0 : 30 + Mathf.RoundToInt(value * 70));
            }
            else Change(pos + grab, 0, 0);
        }

        static void CloseEditor(bool save)
        {
            Preferences(save);
            if (!lobbyPreview && Nodes[Cancel] != null && Nodes[Cancel].root != null)
                Nodes[Cancel].root.gameObject.SetActive(false);
            if (editor != null)
            {
                editor.SetActive(false);
                UnityEngine.Object.Destroy(editor);
            }
            for (int i = 0; i < ControlCount; i++) { Handles[i] = null; HandleRims[i] = null; Captions[i] = null; }
            for (int i = 0; i < 3; i++) { Tabs[i] = null; TabBgs[i] = null; }
            editor = bar = null;
            outline = sizeKnob = alphaKnob = crossH = crossV = null;
            title = sizeValLbl = alphaValLbl = moveToggleLbl = null;
            finger = int.MinValue;
            bool wasLobby = lobbyPreview;
            lobbyPreview = false;
            editorHost = null;
            editorCam = null;
            if (wasLobby && save) WemobaLanNativeRoomUI.ShowToast("自定义键位已保存（方案" + (plan + 1) + "）");
        }

        static void Click(GameObject go)
        {
            string key = go.name;
            if (key == "上下移") { bottom = !bottom; RefreshEditor(); return; }
            if (key == "保存生效" || key == "放弃")
            {
                bool save = key == "保存生效";
                bool wasLobby = lobbyPreview;
                CloseEditor(save);
                if (!wasLobby)
                {
                    for (int i = 0; i < Nodes.Length; i++) Apply(i);
                    WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
                }
                return;
            }
            if (key == "重置此键")
            {
                if (ControlAvailable(selected))
                {
                    Layouts[plan, selected] = new Setting();
                    if (!lobbyPreview) { Apply(selected); WemobaWildRiftTargeting.RefreshSkillOverlapGuard(); }
                    RefreshEditor();
                }
                return;
            }
            if (key == "恢复默认")
                for (int i = 0; i < ControlCount; i++) Layouts[plan, i] = new Setting();
            else if (key.StartsWith("方案")) plan = key[2] - '1';
            else if (ControlAvailable(selected))
            {
                Vector2 dir = key == "左" ? -Vector2.right : key == "右" ? Vector2.right : key == "上" ? Vector2.up : -Vector2.up;
                Change(Center(selected) + dir * 4f, 0, 0);
                return;
            }
            if (!lobbyPreview)
            {
                for (int i = 0; i < Nodes.Length; i++) Apply(i);
                WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
            }
            RefreshEditor();
        }
    }
}
