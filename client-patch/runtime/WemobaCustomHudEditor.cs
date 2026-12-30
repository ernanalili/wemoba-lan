using System;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    internal static partial class WemobaCustomHudLayout
    {
        static readonly Color Navy = new Color(.04f,.11f,.19f,.96f);
        static readonly Color Blue = new Color(.08f,.27f,.39f,.94f);
        static readonly Color Gold = new Color(.98f,.77f,.33f,1f);
        // CRITICAL: Never reference Names.Length here — mcs compiles Editor.cs before Layout.cs!
        static readonly UITexture[] Handles = new UITexture[ControlCount];
        static readonly UILabel[] Tabs = new UILabel[3];
        static readonly UILabel[] Captions = new UILabel[ControlCount];
        // Default 0..10000 normalized screen fractions (X left->right, Y bottom->top) for lobby preview.
        static readonly int[] DefX = { 1350, 8950, 8000, 9450, 7450, 7950, 8800, 9350, 5600, 6250, 6900, 4950, 8750, 1150, 9150, 7400, 8250 };
        static readonly int[] DefY = { 2300, 1950, 1050, 3450, 1450, 3150, 4550, 5750, 1150, 1150, 1150, 1150, 7850, 8250, 8750, 4400, 4400 };
        static readonly int[] DefW = { 148, 104, 62, 62, 78, 78, 78, 78, 64, 64, 64, 64, 78, 156, 86, 66, 66 };
        static readonly int[] DefH = { 148, 104, 54, 54, 78, 78, 78, 78, 64, 64, 64, 64, 78, 156, 56, 54, 54 };
        static GameObject editor, bar;
        static Camera editorCam;
        static GameObject editorHost;
        static bool lobbyPreview;
        static Font font;
        static UIFont bitmap;
        static UILabel title;
        static UITexture sizeKnob, alphaKnob, outline;
        static int selected, finger, lastId, lastSize, lastAlpha;
        static Vector2 grab;
        static bool bottom;
        internal static bool Editing { get { return editor != null; } }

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

        static UITexture Rect(GameObject parent, string name, float x, float y, int w, int h, Color color, int depth, bool hit)
        {
            UITexture r = WemobaPracticeSandbox.CreateSolidRect(parent,name,x,y,w,h,color,depth,parent.layer);
            if (hit) ((BoxCollider)r.gameObject.AddComponent(typeof(BoxCollider))).size = new Vector3(w,h,2f);
            return r;
        }

        static UILabel Label(GameObject parent, string text, int w, int depth)
        {
            return WemobaPracticeSandbox.CreateHudLabel(parent,"Title",0,0,w,32,17,text,Color.white,depth,
                parent.layer,font,bitmap,NGUIText.Alignment.Center);
        }

        static UILabel Button(GameObject parent, string text, int x, int y, int w, UIEventListener.VoidDelegate action)
        {
            UITexture btn = Rect(parent,text,x,y,w,42,Blue,42,true);
            UIEventListener.Get(btn.gameObject).onClick = action;
            return Label(btn.gameObject,text,w-4,43);
        }

        static void BuildAttackButtons()
        {
            WemobaPracticeSandbox.HarvestHudFont(game,out font,out bitmap);
            extras = Panel(game.gameObject, "HudTargets", 12);
            for (int i = 2; i <= 3; i++)
            {
                UITexture btn = Rect(extras,Names[i],0,0,62,54,Blue,10,true);
                Label(btn.gameObject,Names[i],60,11);
                UIEventListener.Get(btn.gameObject).onClick = Attack;
            }
            PositionAttackButtons();
        }

        static void PositionAttackButtons()
        {
            float unit = UIRoot.GetPixelSizeAdjustment(game.gameObject);
            for (int i = 2; i <= 3; i++)
            {
                GameObject btn = extras.transform.Find(Names[i]).gameObject;
                Vector3 pt = cam.WorldToScreenPoint(btn.transform.position);
                pt.x = width * (1f-WemobaSkillMargin.GetBattleRightInsetRatio()) - (i == 2 ? 194 : 45) / unit;
                pt.y = (i == 2 ? 44 : 196) / unit;
                btn.transform.position = cam.ScreenToWorldPoint(pt);
                Bind(i,btn);
            }
        }

        static void Attack(GameObject go) { LanHooks.AttackGroup(go.name == Names[2] ? 1 : 2); }

        static UITexture Slider(string name, int x)
        {
            UITexture track = Rect(bar,name,x,-30,184,40,Blue,42,true);
            UIEventListener e = UIEventListener.Get(track.gameObject);
            e.onPress = Press;
            e.onDrag = Drag;
            Rect(track.gameObject,"Rail",0,0,160,4,Color.white,43,false);
            return Rect(track.gameObject,"Thumb",0,0,14,32,Gold,44,false);
        }

        internal static void Open(GameObject go)
        {
            if (Editing || WemobaLanSession.IsReplayMode || !WemobaWildRiftTargeting.InBattle) return;
            retry = 0;
            Tick();
            if (cam == null || game == null || extras == null) return;
            UIManager.Instance.DisableInterface("pvpSetUp");
            Messenger.Broadcast("PVPSettingOK");
            LanHooks.ClearHoldNormalAttackState();
            WemobaInputBuffer.Clear("hud");
            if (joy != null && joy.GestureIndex >= 0) joy.StopMove();
            WemobaSkillCancelFix.CancelEditorGestures();
            if (Nodes[Cancel] != null) Nodes[Cancel].root.gameObject.SetActive(true);
            lobbyPreview = false;
            editorHost = game.gameObject;
            editorCam = cam;
            OpenEditorUi(900);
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
                OpenEditorUi(5400);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaCustomHud] OpenFromLobby failed: " + ex.Message);
            }
        }

        internal static void TickLobbyEditor()
        {
            if (!lobbyPreview || editor == null) return;
            if (!string.Equals(Application.loadedLevelName, "mainmenu", StringComparison.OrdinalIgnoreCase) ||
                WemobaLanSession.IsOnlineGame)
            {
                CloseEditor(false);
                return;
            }
            width = Screen.width > 0 ? Screen.width : width;
            height = Screen.height > 0 ? Screen.height : height;
            RefreshEditor();
        }

        static void OpenEditorUi(int depth)
        {
            lastId = -1;
            selected = 1; finger = int.MinValue; bottom = false;
            editor = Panel(editorHost, "HudEditor", depth);
            Color bgTint = lobbyPreview ? new Color(.03f,.08f,.14f,.94f) : new Color(.01f,.04f,.08f,.62f);
            Rect(editor,"Shield",0,0,6000,4000,bgTint,1,true);
            if (lobbyPreview)
            {
                UILabel hint = Label(editor,"大厅键位预览 · 拖动按键调整位置，保存后进入所有对局自动生效",780,3);
                hint.color = new Color(.78f,.88f,1f,.72f);
                hint.transform.localPosition = new Vector3(0f, 30f, 0f);
            }
            outline = Rect(editor,"Selection",0,0,84,64,Gold,7,false);
            for (int i = 0; i < ControlCount; i++)
            {
                int w = lobbyPreview ? DefW[i] : 76;
                int h = lobbyPreview ? DefH[i] : 56;
                UITexture handle = Rect(editor,Names[i],0,0,w,h,Blue,5,true);
                Handles[i] = handle;
                Captions[i] = Label(handle.gameObject,Names[i],Mathf.Max(60, w-4),6);
                UIEventListener e = UIEventListener.Get(handle.gameObject);
                e.onPress = Press;
                e.onDrag = Drag;
            }
            bar = Rect(editor,"Tools",0,0,834,124,Navy,40,true).gameObject;
            for (int i = 0; i < 3; i++) Tabs[i] = Button(bar,"方案"+(i+1),-370+i*82,30,76,Click);
            title = Label(bar,"",240,41);
            ((BoxCollider)title.gameObject.AddComponent(typeof(BoxCollider))).size = new Vector3(240,40,2);
            UIEventListener.Get(title.gameObject).onClick = NextControl;
            title.transform.localPosition = new Vector3(-45,30,0);
            Button(bar,"恢复默认",129,30,96,Click);
            Button(bar,"上下移",222,30,78,Click);
            Button(bar,"放弃",299,30,68,Click);
            Button(bar,"保存生效",376,30,78,Click);
            Label(bar,"大小",54,42).transform.localPosition = new Vector3(-382,-30,0);
            sizeKnob = Slider("Size",-258);
            Label(bar,"透明度",64,42).transform.localPosition = new Vector3(-126,-30,0);
            alphaKnob = Slider("Alpha",0);
            string[] arrows = { "左", "右", "上", "下" };
            for (int i=0;i<4;i++) Button(bar,arrows[i],146+i*75,-30,66,Click);
            RefreshEditor();
        }

        static Vector2 Center(int i)
        {
            Setting a = Layouts[plan,i];
            if (a.Active) return new Vector2(width*a.x*.0001f,height*a.y*.0001f);
            if (lobbyPreview)
            {
                bool leftMode = WemobaSkillCancelFix.ReadUiModeSafe() == 1;
                int fx = leftMode ? (10000 - DefX[i]) : DefX[i];
                return new Vector2(width * fx * .0001f, height * DefY[i] * .0001f);
            }
            Transform t = i == Stick ? joy.areaSprite.transform : Nodes[i].root;
            return editorCam.WorldToScreenPoint(t.position);
        }

        static void NextControl(GameObject go)
        {
            for (int i = 1; i <= ControlCount; ++i)
            {
                int id = (selected + i) % ControlCount;
                if (Handles[id] == null || !Handles[id].gameObject.activeSelf) continue;
                selected = id;
                return;
            }
        }

        static bool ControlAvailable(int i)
        {
            if (lobbyPreview) return true;
            Binding b = Nodes[i];
            return b != null && b.root != null && (i == Cancel || b.root.gameObject.activeInHierarchy);
        }

        static void RefreshEditor()
        {
            if (editor == null || editorHost == null || editorCam == null) return;
            float unit = UIRoot.GetPixelSizeAdjustment(editorHost);
            float scale = Mathf.Min(1f,width*unit/850f);
            bar.transform.localScale = Vector3.one*scale;
            bar.transform.localPosition = Vector3.up * ((bottom ? -1 : 1)*(height*unit*.5f-68*scale));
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
                if (lobbyPreview) r.transform.localScale = Vector3.one * k;
                Vector2 pos = Center(i);
                Vector3 pt = editorCam.WorldToScreenPoint(r.transform.position);
                pt.x = Mathf.Clamp(pos.x,38/unit,width-38/unit);
                pt.y = Mathf.Clamp(pos.y,28/unit,height-28/unit);
                r.transform.position = editorCam.ScreenToWorldPoint(pt);
                Color c = i == selected ? new Color(.72f,.42f,.06f,.92f*al) : new Color(.06f,.26f,.42f,.78f*al);
                r.color = c;
                r.depth = i == selected ? 8 : 5;
                Captions[i].depth = r.depth+1;
                if (i == selected)
                {
                    outline.transform.position = r.transform.position;
                    outline.width = r.width + 6;
                    outline.height = r.height + 6;
                    outline.transform.localScale = r.transform.localScale;
                }
            }
            if (outline.gameObject.activeSelf != (Handles[selected] != null && Handles[selected].gameObject.activeSelf))
                outline.gameObject.SetActive(Handles[selected] != null && Handles[selected].gameObject.activeSelf);
            for (int i=0;i<3;i++) Tabs[i].color = i == plan ? Gold : Color.white;
            Setting cur = Layouts[plan,selected];
            int s = cur.Active ? cur.size : 100, v = cur.Active ? cur.alpha : 100;
            if (lastId != selected || lastSize != s || lastAlpha != v || title.text.Length == 0)
            {
                lastId = selected; lastSize = s; lastAlpha = v;
                title.text = Names[selected]+"  >   "+s+"%   /   "+v+"%";
            }
            title.color = Gold;
            sizeKnob.transform.localPosition = Vector3.right*((s-60)*160f/90-80);
            alphaKnob.transform.localPosition = Vector3.right*((v-30)*160f/70-80);
        }

        static void Change(Vector2 pos, int size, int alpha)
        {
            if (!ControlAvailable(selected)) return;
            Setting a = Layouts[plan,selected];
            if (!a.Active) a.size = a.alpha = 100;
            if (size > 0) a.size = size;
            if (alpha > 0) a.alpha = alpha;
            float baseRad = selected == Stick ? (lobbyPreview ? 74f : radius) : 38f;
            float pad = baseRad * a.size * .01f / UIRoot.GetPixelSizeAdjustment(editorHost);
            a.x = Mathf.RoundToInt(10000f*Mathf.Clamp(pos.x,pad,width-pad)/width);
            a.y = Mathf.RoundToInt(10000f*Mathf.Clamp(pos.y,pad,height-pad)/height);
            Layouts[plan,selected] = a;
            if (!lobbyPreview)
            {
                Apply(selected);
                WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
            }
            else RefreshEditor();
        }

        static void Press(GameObject go, bool down)
        {
            if (!down)
            {
                if (finger == UICamera.currentTouchID) finger = int.MinValue;
                return;
            }
            if (finger != int.MinValue) return;
            finger = UICamera.currentTouchID;
            for (int i=0;i<Handles.Length;i++)
                if (Handles[i] != null && Handles[i].gameObject == go)
                {
                    selected = i;
                    grab = Center(i) - UICamera.currentTouch.pos;
                    if (lobbyPreview) RefreshEditor();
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
                float value = Mathf.Clamp01(.5f+go.transform.InverseTransformPoint(editorCam.ScreenToWorldPoint(pt)).x/160f);
                bool size = go.name == "Size";
                Change(Center(selected), size ? 60+Mathf.RoundToInt(value*90) : 0, size ? 0 : 30+Mathf.RoundToInt(value*70));
            }
            else Change(pos+grab,0,0);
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
            for (int i = 0; i < ControlCount; i++) { Handles[i] = null; Captions[i] = null; }
            for (int i = 0; i < 3; i++) Tabs[i] = null;
            editor = bar = null;
            outline = sizeKnob = alphaKnob = null;
            title = null;
            bool wasLobby = lobbyPreview;
            lobbyPreview = false;
            editorHost = null;
            editorCam = null;
            if (wasLobby && save) WemobaLanNativeRoomUI.ShowToast("自定义键位已保存（方案" + (plan + 1) + "）");
        }

        static void Click(GameObject go)
        {
            string key = go.name;
            if (key == "上下移") { bottom = !bottom; if (lobbyPreview) RefreshEditor(); return; }
            if (key == "保存生效" || key == "放弃")
            {
                bool save = key == "保存生效";
                bool wasLobby = lobbyPreview;
                CloseEditor(save);
                if (!wasLobby)
                {
                    for (int i=0;i<Nodes.Length;i++) Apply(i);
                    WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
                }
                return;
            }
            if (key == "恢复默认")
                for (int i=0;i<ControlCount;i++) Layouts[plan,i] = new Setting();
            else if (key.StartsWith("方案")) plan = key[2]-'1';
            else if (ControlAvailable(selected))
            {
                Vector2 dir = key=="左" ? -Vector2.right : key=="右" ? Vector2.right : key=="上" ? Vector2.up : -Vector2.up;
                Change(Center(selected)+dir*2f,0,0);
            }
            if (lobbyPreview) RefreshEditor();
            else
            {
                for (int i=0;i<Nodes.Length;i++) Apply(i);
                WemobaWildRiftTargeting.RefreshSkillOverlapGuard();
            }
        }
    }
}
