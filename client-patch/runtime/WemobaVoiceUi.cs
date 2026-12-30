using MAMI;
using MAMI_Logic;
using Moba;
using UnityEngine;
using Voice = WemobaLan.WemobaVoiceClient;
using Lan = WemobaLan.WemobaLanSession;

namespace WemobaLan
{
    internal static class WemobaVoiceUi
    {
        static readonly Color Green = new Color(.40f, 1f, .66f);
        static readonly Color Gold = new Color(1f, .83f, .38f);
        static readonly Color Grey = new Color(.65f, .70f, .76f);
        static readonly Color Glass = new Color(.045f, .13f, .21f, .94f);
        static GameObject header, hud, effect, menu;
        static UILabel speaker, mic, channel, status, hudSpeaker, hudMic;
        static VoiceButton nativeMic;
        static VoiceToggleButton nativeSpeaker;
        static MobaMiniMap miniMap;
        static Transform lastPanel;
        static int headerWidth, headerHeight;
        static bool needsBind;
        static Font font;
        static UIFont bitmap;
        static float nextRefresh, pressTime;
        static bool picking;
        static readonly GameObject[] seats = new GameObject[10];

        static bool Online { get { return Lan.IsOnlineGame && !Lan.IsReplayMode && Voice.Available; } }

        static void Set(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active) go.SetActive(active);
        }

        static void Remove(ref GameObject go)
        {
            Set(go, false);
            if (go != null) Object.Destroy(go);
            go = null;
        }

        static void MicClick(GameObject go) { Voice.ToggleMic(); }
        static void ChannelClick(GameObject go) { Voice.ToggleChannel(); }
        static void SpeakerPress(GameObject go, bool down)
        {
            if (down) pressTime = Time.realtimeSinceStartup;
        }

        static void SpeakerClick(GameObject go)
        {
            if (Time.realtimeSinceStartup - pressTime < .55f) { Voice.ToggleSpeaker(); return; }
            if (menu != null) { Remove(ref menu); return; }
            GameObject parent = Online ? hud : header;
            if (parent == null) return;
            Camera cam = NGUITools.FindCameraForLayer(parent.layer);
            if (cam == null) return;
            menu = NGUITools.AddChild(parent);
            menu.name = "VoiceMute";
            // Expand towards the centre even when the player has dragged VoiceBar.
            Vector3 pt = cam.WorldToScreenPoint(go.transform.position);
            menu.transform.localPosition = parent.transform.InverseTransformPoint(go.transform.position) +
                new Vector3(pt.x < Screen.width / 2 ? 107 : -107,
                pt.y < Screen.height / 2 ? 76 : -76, 0);
            for (int i = 0; i < seats.Length; ++i)
            {
                UILabel label = Button(menu, (i % 5 - 2) * 51, 48, (i + 1).ToString(), SeatClick);
                GameObject seat = label.transform.parent.gameObject;
                seats[i] = seat;
                seat.transform.localPosition += Vector3.up * (i < 5 ? 21 : -21);
                label.color = Voice.IsMuted(i) ? Grey : Green;
                if (i == Lan.MySlot) Set(seat, false);
            }
            WemobaLanNativeRoomUI.ShowToast("点选号位静音或取消静音");
        }

        static void SeatClick(GameObject go)
        {
            for (int i = 0; i < seats.Length; ++i)
                if (seats[i] == go) Voice.ToggleSlotMute(i);
            Remove(ref menu);
        }

        static UILabel Label(GameObject parent, int width, string text)
        {
            UILabel label = WemobaPracticeSandbox.CreateHudLabel(parent, "Caption", 0, 0, width, 32, 18, text,
                Color.white, 192, parent.layer, font, bitmap, NGUIText.Alignment.Center);
            label.supportEncoding = false;
            return label;
        }

        static UILabel Button(GameObject parent, int x, int w, string text, UIEventListener.VoidDelegate click)
        {
            UITexture bg = WemobaPracticeSandbox.CreateSolidRect(parent, "Voice" + text, x, 0, w, 38,
                Glass, 190, parent.layer);
            bg.mainTexture = WemobaCustomHudArt.BtnFill;
            ((BoxCollider)bg.gameObject.AddComponent(typeof(BoxCollider))).size = new Vector3(w, 38, 2);
            UIEventListener ev = UIEventListener.Get(bg.gameObject);
            ev.onClick = click;
            if (text == "听筒") ev.onPress = SpeakerPress;
            return Label(bg.gameObject, w - 4, text);
        }

        static void GetFont(Transform parent)
        {
            UILabel source = parent.GetComponentInChildren(typeof(UILabel)) as UILabel;
            font = source == null ? null : source.trueTypeFont;
            bitmap = source == null ? null : source.bitmapFont;
        }

        static void Header(Transform parent, bool select)
        {
            if (header != null && (header.transform.parent != parent || picking != select ||
                headerWidth != Screen.width || headerHeight != Screen.height))
            {
                Remove(ref menu);
                Remove(ref header);
            }
            if (parent == null || header != null) return;
            picking = select;
            headerWidth = Screen.width;
            headerHeight = Screen.height;
            GetFont(parent);
            header = NGUITools.AddChild(parent.gameObject);
            header.name = "WemobaVoice";
            UIRoot root = WemobaLanNativeRoomUI.FindParentUIRoot(parent);
            float height = root != null ? root.activeHeight : 640;
            float half = height * Screen.width / (2f * Screen.height);
            float safe = half * (1f - 2f * WidescreenSafe55.GetSafeInsetRatio());
            // Reserve 100 units for Back and the central 460 for the room title.
            float scale = Mathf.Clamp((safe - 340f) / 190f, .5f, 1f);
            float x = 236f + (select ? 58 : 90) * scale;
            header.transform.localPosition = new Vector3(-x, height * .5f - 34f, 0);
            header.transform.localScale = Vector3.one * scale;
            speaker = Button(header, select ? -26 : -59, 60, "听筒", SpeakerClick);
            mic = Button(header, select ? 30 : -3, 44, "麦", MicClick);
            channel = select ? null : Button(header, 56, 64, "全房", ChannelClick);
            status = null;
            if (!select)
            {
                status = Label(header, 174, "");
                status.transform.localPosition = new Vector3(0, -30, 0);
                status.color = Green;
            }
        }

        // Called from existing HUD discovery. Resolve inactive components before their Apollo Start.
        internal static GameObject BindHud(Transform panel, MobaMiniMap map)
        {
            if (panel == null) return null;
            miniMap = map;
            lastPanel = panel;
            needsBind = !Online;
            Transform original = panel.Find("Voice");
            if (!Online)
            {
                if (original != null) Set(original.gameObject, false);
                Set(hud, false);
                return null;
            }
            if (hud != null && hud.transform.parent == panel)
            {
                Set(hud, true);
                return hud;
            }
            GetFont(panel);
            nativeMic = null;
            nativeSpeaker = null;
            effect = null;
            hudSpeaker = hudMic = null;
            if (original != null)
            {
                Component[] mics = original.gameObject.GetComponentsInChildren(typeof(VoiceButton), true);
                Component[] speakers = original.gameObject.GetComponentsInChildren(typeof(VoiceToggleButton), true);
                if (mics.Length > 0 && speakers.Length > 0)
                {
                    nativeMic = (VoiceButton)mics[0];
                    nativeSpeaker = (VoiceToggleButton)speakers[0];
                    nativeMic.enabled = nativeSpeaker.enabled = false;
                    hud = original.gameObject;
                    Set(hud, true);
                    Set(nativeMic.gameObject, true);
                    Set(nativeSpeaker.gameObject, true);
                    UIEventListener.Get(nativeMic.gameObject).onClick = MicClick;
                    UIEventListener ev = UIEventListener.Get(nativeSpeaker.gameObject);
                    ev.onClick = SpeakerClick;
                    ev.onPress = SpeakerPress;
                    if (nativeMic.SpriteToggleCD != null) nativeMic.SpriteToggleCD.fillAmount = 0;
                    if (nativeMic.LabelCooldown != null) nativeMic.LabelCooldown.text = "";
                    RefreshNative();
                    return hud;
                }
                Set(original.gameObject, false);
            }
            hud = NGUITools.AddChild(panel.gameObject);
            hud.name = "WemobaVoice";
            hud.transform.localPosition = new Vector3(-300, 184, 0);
            hudSpeaker = Button(hud, -26, 60, "听筒", SpeakerClick);
            hudMic = Button(hud, 30, 44, "麦", MicClick);
            return hud;
        }

        static void RefreshNative()
        {
            Set(nativeSpeaker.gameObject, true);
            Set(nativeMic.gameObject, true);
            if (nativeSpeaker.SpriteDisable != null) nativeSpeaker.SpriteDisable.alpha = Voice.SpeakerEnabled ? 0f : 1f;
            if (nativeMic.SpriteDisable != null) nativeMic.SpriteDisable.alpha = Voice.MicEnabled ? 0f : 1f;
            if (nativeMic.SpriteIcon != null && nativeMic.IsSpriteMutual)
                nativeMic.SpriteIcon.alpha = Voice.MicEnabled ? 1f : 0f;
            bool talking = Voice.IsLocalSpeaking();
            if (talking && effect == null && nativeMic.EffectCallingPrefab != null)
                effect = NGUITools.AddChild(nativeMic.gameObject, nativeMic.EffectCallingPrefab);
            Set(effect, talking);
        }

        static void RefreshMap()
        {
            if (miniMap == null || miniMap.allyHeroItems == null) return;
            for (int i = 0; i < miniMap.allyHeroItems.Length; ++i)
            {
                GameObject go = miniMap.allyHeroItems[i];
                if (go == null || !go.activeInHierarchy) continue;
                AllyHeroInfo ally = go.GetComponent(typeof(AllyHeroInfo)) as AllyHeroInfo;
                if (ally == null || ally.actorInfoRef == null) continue;
                int slot;
                bool speaking = Lan.TryResolveOnlineActorSlot(ally.actorInfoRef.Target as ActorInfo, out slot)
                    && Voice.IsSlotSpeaking(slot);
                if (ally.voice != null && ally.voice.gameObject.activeSelf != speaking) ally.SetVoiceState(speaking);
            }
        }

        static void RefreshLabels(UILabel sp, UILabel mc)
        {
            bool flash = ((int)(Time.realtimeSinceStartup * 5) & 1) != 0;
            bool remote = false;
            string names = "";
            for (int i = 0; i < 10; ++i)
            {
                if (!Voice.IsSlotSpeaking(i)) continue;
                if (i != Lan.MySlot) remote = true;
                if (status != null) names += (names.Length == 0 ? "" : "、") + (i + 1);
            }
            if (status != null) status.text = names.Length == 0 ? "" : names + " 号位正在说话";
            sp.color = !Voice.SpeakerEnabled ? Grey : (remote && flash ? Gold : Green);
            mc.color = Voice.Pending ? Gold : (!Voice.MicEnabled ? Grey : (Voice.IsLocalSpeaking() && flash ? Gold : Green));
            if (channel != null)
            {
                channel.text = Voice.RoomAllChannel ? "全房" : "同队";
                channel.color = Voice.RoomAllChannel ? Gold : Green;
            }
        }

        internal static void Tick()
        {
            if (Time.realtimeSinceStartup < nextRefresh) return;
            nextRefresh = Time.realtimeSinceStartup + .1f;
            Transform parent = null;
            bool select = Lan.PickingHeroViaNativeUI;
            if (Voice.Available && Lan.IsOnlineRoom && !Lan.IsOnlineGame)
            {
                if (select && WemobaLanNativeRoomUI.ActiveHeroSelectPanel != null)
                    parent = WemobaLanNativeRoomUI.ActiveHeroSelectPanel.transform;
                if (!select && WemobaLanNativeRoomUI.ActiveTeamPanel != null)
                    parent = WemobaLanNativeRoomUI.ActiveTeamPanel.transform;
            }
            Header(parent, select);
            if (header != null) RefreshLabels(speaker, mic);
            if (!Online)
            {
                if (hud != null && hud.activeSelf) { Set(hud, false); RefreshMap(); }
                return;
            }
            if ((hud == null || needsBind) && lastPanel != null)
                WemobaCustomHudLayout.BindVoiceBar(BindHud(lastPanel, miniMap));
            if (hud == null) return;
            Set(hud, true);
            if (nativeMic != null && nativeSpeaker != null) RefreshNative();
            else if (hudSpeaker != null && hudMic != null) RefreshLabels(hudSpeaker, hudMic);
            RefreshMap();
        }

        internal static void Shutdown()
        {
            Remove(ref menu);
            Remove(ref header);
            Set(hud, false);
            RefreshMap();
            miniMap = null;
            lastPanel = null;
        }
    }
}
