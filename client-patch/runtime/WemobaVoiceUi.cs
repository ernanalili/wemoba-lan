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
        static Transform bound, hud;
        static GameObject effect;
        static VoiceButton mic;
        static VoiceToggleButton speaker;
        static MobaMiniMap miniMap;
        static PVPHeroSelectCtrl select;
        static int speakingMask;
        static float nextRefresh;

        static bool Online { get { return Lan.IsOnlineGame && !Lan.IsReplayMode && Voice.Available; } }

        static void Set(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active) go.SetActive(active);
        }

        internal static void HideButtons(Transform parent)
        {
            if (parent == null) return;
            Transform m = parent.Find("YUYIN_Voice");
            Transform s = parent.Find("YUYIN_Voice_Toggle");
            if (m != null) Set(m.gameObject, false);
            if (s != null) Set(s.gameObject, false);
        }

        static void MicClick(GameObject go) { Voice.ToggleMic(); RefreshNative(); }
        static void SpeakerClick(GameObject go) { Voice.ToggleSpeaker(); RefreshNative(); }

        // Remove only the native button targets. Other HUD listeners share these event names.
        static void Unsubscribe(string key, MonoBehaviour button)
        {
            System.Delegate chain;
            if (!Messenger.eventTable.TryGetValue(key, out chain) || chain == null) return;
            System.Delegate[] handlers = chain.GetInvocationList();
            for (int i = 0; i < handlers.Length; ++i)
                if (object.ReferenceEquals(handlers[i].Target, button))
                    chain = System.Delegate.Remove(chain, handlers[i]);
            if (chain == null) Messenger.eventTable.Remove(key);
            else Messenger.eventTable[key] = chain;
        }

        static void Isolate(MonoBehaviour button)
        {
            button.enabled = false;
            Unsubscribe("UI_Voice_SpakerChange", button);
            Unsubscribe("UI_Voice_JoinRoomFinish", button);
            if (button is VoiceButton)
            {
                Unsubscribe("UI_Voice_StateChange", button);
                Unsubscribe("UI_Voice_FakeSpeakerClose", button);
                button.CancelInvoke("CloseVoiceTips");
            }
        }

        static void IsolateDuplicates(Transform other)
        {
            if (other == null) return;
            Component[] buttons = other.gameObject.GetComponentsInChildren(typeof(VoiceButton), true);
            for (int i = 0; i < buttons.Length; ++i) Isolate((VoiceButton)buttons[i]);
            buttons = other.gameObject.GetComponentsInChildren(typeof(VoiceToggleButton), true);
            for (int i = 0; i < buttons.Length; ++i) Isolate((VoiceToggleButton)buttons[i]);
        }

        static void TakeOver(MonoBehaviour button, UIEventListener.VoidDelegate click)
        {
            // Activating an unused prefab runs Awake and installs its native delegates synchronously.
            Set(button.gameObject, true);
            Isolate(button);
            UIEventListener.Get(button.gameObject).onClick = click;
        }

        static void Bind(Transform parent)
        {
            if (parent != bound || (parent != null && (mic == null || speaker == null)))
            {
                if (mic != null) Set(mic.gameObject, false);
                if (speaker != null) Set(speaker.gameObject, false);
                if (effect != null) Object.Destroy(effect);
                effect = null;
                bound = parent;
                mic = null;
                speaker = null;
                if (parent == null) return;
                Component[] mics = parent.gameObject.GetComponentsInChildren(typeof(VoiceButton), true);
                Component[] speakers = parent.gameObject.GetComponentsInChildren(typeof(VoiceToggleButton), true);
                if (mics.Length > 0) mic = (VoiceButton)mics[0];
                if (speakers.Length > 0) speaker = (VoiceToggleButton)speakers[0];
                if (mic == null || speaker == null) return;
                TakeOver(mic, MicClick);
                TakeOver(speaker, SpeakerClick);
                if (parent.name == "UI_Select")
                {
                    // Native solo setup moves the mic into the fast chat slot.
                    speaker.transform.localPosition = new Vector3(54f, -263.39f, 0f);
                    mic.transform.localPosition = new Vector3(130f, -263.39f, 0f);
                }
                Set(mic.goVoiceTips, false);
                if (mic.SpriteToggleCD != null) mic.SpriteToggleCD.fillAmount = 0;
                if (mic.LabelCooldown != null) mic.LabelCooldown.text = "";
            }
            RefreshNative();
        }

        static void RefreshNative()
        {
            if (mic == null || speaker == null) return;
            Set(speaker.gameObject, true);
            Set(mic.gameObject, true);
            if (speaker.SpriteDisable != null) speaker.SpriteDisable.alpha = Voice.SpeakerEnabled ? 0f : 1f;
            if (speaker.SpriteIcon != null) speaker.SpriteIcon.alpha = 1f;
            if (mic.SpriteDisable != null) mic.SpriteDisable.alpha = Voice.MicEnabled ? 0f : 1f;
            if (mic.SpriteIcon != null) mic.SpriteIcon.alpha = !mic.IsSpriteMutual || Voice.MicEnabled ? 1f : 0f;
            bool talking = Voice.IsLocalSpeaking();
            if (talking && effect == null && mic.EffectCallingPrefab != null)
                effect = NGUITools.AddChild(mic.gameObject, mic.EffectCallingPrefab);
            Set(effect, talking);
        }

        static Transform MapVoice(MobaMiniMap map)
        {
            if (map == null) return null;
            Transform bar = map.transform.Find("MiniMap/Voice");
            if (bar != null) return bar;
            Component[] buttons = map.gameObject.GetComponentsInChildren(typeof(VoiceButton), true);
            for (int i = 0; i < buttons.Length; ++i)
            {
                bar = buttons[i].transform.parent;
                if (bar != null && bar != map.transform &&
                    bar.gameObject.GetComponentsInChildren(typeof(VoiceToggleButton), true).Length > 0) return bar;
            }
            return null;
        }

        internal static GameObject BindHud(Transform panel, MobaMiniMap map)
        {
            miniMap = map;
            Transform gameplay = panel != null ? panel.Find("Voice") : null;
            // GamePlay.Start leaves a disabled duplicate in the 5v5 prefab.
            Transform mapped = MapVoice(map);
            bool useMap = BattleUitls.Is5v5Mode() || WemobaSurrenderAndModeRules.IsAramMap(BattleServerLogicCtrl.iMapID);
            hud = gameplay == null || (mapped != null && useMap) ? mapped : gameplay;
            if (gameplay != null) Set(gameplay.gameObject, Online && hud == gameplay);
            if (mapped != null) Set(mapped.gameObject, Online && hud == mapped);
            if (!Online || hud == null) return null;
            IsolateDuplicates(hud == gameplay ? mapped : gameplay);
            Bind(hud);
            return hud.gameObject;
        }

        static void RefreshStatus(PVPHeroSelectCtrl ctrl, int size)
        {
            if (select != ctrl)
            {
                if (select != null) RefreshBubbles(0);
                speakingMask = 0;
                select = ctrl;
            }
            if (ctrl == null) return;
            int mask = 0;
            int first = Lan.MyTeam == 1 ? 0 : size;
            for (int i = 0; i < size; ++i)
                if (Voice.IsSlotSpeaking(first + i)) mask |= 1 << i;
            RefreshBubbles(mask);
        }

        static void RefreshBubbles(int mask)
        {
            RoomChatStatusCtrl[] bubbles = select.myTeamChatStatus;
            for (int i = 0; bubbles != null && i < bubbles.Length; ++i)
            {
                RoomChatStatusCtrl bubble = bubbles[i];
                if (bubble == null || ((speakingMask | mask) & (1 << i)) == 0) continue;
                // Show() queues a delayed Hide on every call. Own only speaking slots.
                Set(bubble.gameObject, (mask & (1 << i)) != 0);
            }
            speakingMask = mask;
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

        // CombatInterface.PopulateHeroInfo puts the local hero first, then Team.Members in order.
        static readonly GameObject[] muteButtons = new GameObject[5];
        static readonly int[] muteSlots = new int[5];

        static void MuteClick(GameObject go)
        {
            if (!Online) return;
            for (int i = 1; i < muteButtons.Length; ++i)
                if (muteButtons[i] == go)
                {
                    Voice.ToggleMute(muteSlots[i]);
                    Set(go.transform.Find("Disable").gameObject, Voice.IsMuted(muteSlots[i]));
                    return;
                }
        }

        static GameObject CreateMuteButton(UITexture head)
        {
            // Clone only the two native sprites. Cloning VoiceToggleButton would run Apollo Awake.
            GameObject go = NGUITools.AddChild(head.gameObject);
            go.name = "TeammateSpeaker";
            go.transform.localPosition = new Vector3(-56f, 0f, 0f);
            UIWidget hit = (UIWidget)go.AddComponent(typeof(UIWidget));
            hit.width = hit.height = 44;
            hit.depth = head.depth + 24;
            BoxCollider box = (BoxCollider)go.AddComponent(typeof(BoxCollider));
            box.size = new Vector3(44f, 44f, 1f);
            for (int i = 0; i < 2; ++i)
            {
                UISprite source = i == 0 ? speaker.SpriteIcon : speaker.SpriteDisable;
                GameObject icon = NGUITools.AddChild(go, source.gameObject);
                icon.name = i == 0 ? "Speaker" : "Disable";
                icon.transform.localPosition = Vector3.zero;
                UISprite sprite = (UISprite)icon.GetComponent(typeof(UISprite));
                sprite.width = sprite.height = 36;
                sprite.depth = hit.depth + i + 1;
                sprite.alpha = 1f;
                Set(icon, true);
            }
            UIEventListener.Get(go).onClick = MuteClick;
            return go;
        }

        static void RefreshMuteButtons()
        {
            CombatInterface board = null;
            if (Online && speaker != null && speaker.SpriteIcon != null && speaker.SpriteDisable != null &&
                UIManager.Instance != null)
            {
                GameObject panel = UIManager.Instance.GetInterface(BattleUitls.Is5v5Mode() ? "CombatInterface5v5" : "CombatInterface");
                if (panel != null && panel.activeInHierarchy)
                    board = panel.GetComponent(typeof(CombatInterface)) as CombatInterface;
            }
            int row = 1;
            BattleActor self = board != null ? BattleUitls.GetOwnerControlledActor() : null;
            if (self != null && self.Team != null && board.infos != null)
            {
                for (int i = 0; i < self.Team.Members.Count && row < muteButtons.Length && row < board.infos.Length; ++i)
                {
                    BattleActor ally = self.Team.Members[i];
                    if (ally == null || ally == self || ally.ActorType != 0) continue;
                    AgainstHeroInfo item = board.infos[row];
                    int slot;
                    if (item != null && item.headIcon != null && Lan.TryResolveOnlineActorSlot(ally.actorInfo, out slot) &&
                        Voice.CanMute(slot))
                    {
                        GameObject go = muteButtons[row];
                        if (go == null || go.transform.parent != item.headIcon.transform)
                        {
                            if (go != null) Object.Destroy(go);
                            muteButtons[row] = go = CreateMuteButton(item.headIcon);
                        }
                        muteSlots[row] = slot;
                        Set(go, true);
                        Set(go.transform.Find("Disable").gameObject, Voice.IsMuted(slot));
                    }
                    else Set(muteButtons[row], false);
                    ++row;
                }
            }
            for (; row < muteButtons.Length; ++row) Set(muteButtons[row], false);
        }

        internal static void Tick()
        {
            if (Time.realtimeSinceStartup < nextRefresh) return;
            nextRefresh = Time.realtimeSinceStartup + .1f;
            Transform parent = null;
            PVPHeroSelectCtrl picking = null;
            if (hud != null && hud.gameObject.activeSelf != Online)
            {
                Set(hud.gameObject, Online);
                WemobaCustomHudLayout.BindVoiceBar(Online ? hud.gameObject : null);
                if (!Online) RefreshMap();
            }
            if (Online)
            {
                parent = hud;
                RefreshMap();
            }
            else if (Voice.Available && Lan.IsOnlineRoom && !Lan.IsOnlineGame && !Lan.IsReplayMode)
            {
                PVPTeamPanelCtrl room = WemobaLanNativeRoomUI.ActiveTeamPanel;
                if (Lan.PickingHeroViaNativeUI)
                {
                    picking = WemobaLanNativeRoomUI.ActiveHeroSelectPanel;
                    if (picking != null)
                    {
                        GameObject branch = WemobaLanNativeRoomUI.SelectionContainer(picking);
                        if (branch != null && branch.activeInHierarchy)
                        {
                            parent = branch.transform;
                            GameObject other = branch == picking.UI_Select ? picking.UI_Ban : picking.UI_Select;
                            if (parent != bound && other != null) IsolateDuplicates(other.transform);
                        }
                    }
                }
                else if (room != null && room.gameObject.activeInHierarchy)
                {
                    Transform sender = room.transform.Find("Left_logic/info/chatroom/Sender/GameObject");
                    if (sender != null && sender.gameObject.activeInHierarchy) parent = sender;
                }
            }
            Bind(parent);
            RefreshMuteButtons();
            RoomSnapshotData snap = Lan.CurrentRoom;
            RefreshStatus(picking, snap == null ? 0 : snap.TeamSize);
        }

        internal static void Shutdown()
        {
            Bind(null);
            RefreshMuteButtons();
            RefreshStatus(null, 0);
            if (hud != null) Set(hud.gameObject, false);
            RefreshMap();
            miniMap = null;
            hud = null;
        }
    }
}
