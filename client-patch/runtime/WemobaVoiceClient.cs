using System;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

namespace WemobaLan
{
    internal static partial class WemobaVoiceClient
    {
        const string SpeakerPref = "Wemoba.Voice.Speaker";
        internal sealed class Session
        {
            internal readonly WemobaVoiceCodec.Mixer Mixer = new WemobaVoiceCodec.Mixer(prefMutedMask);
            internal readonly object SendLock = new object();
            internal volatile WemobaVoiceAndroidAudio.Device Recorder, Player;
            internal volatile int TeamMask;
            internal readonly byte[] Audio = new byte[180], Heartbeat = new byte[16];
            internal string Host, Room;
            internal int Port, Sequence;
            internal volatile Socket Transport;
            internal volatile bool Running, Capture, Play, CaptureFailed, PlayFailed, Acked;
            internal volatile int Slot, Channel, LastAck, LastLocal;
            internal bool Lobby, PreferAll = true, Warned;
            internal int WaitSince;
        }

        static Session current;
        static bool paused, unfocused, waiting;
        static int remainingMs, checkedAt;
        static string prefRoom;
        static bool prefMic, prefAll = true;
        static int prefMutedMask;
        internal static bool SpeakerEnabled = true;
        internal static bool MicEnabled { get; private set; }
        internal static bool RoomAllChannel { get { return current != null && current.Channel == 1; } }
        internal static bool UdpAcked { get { return current != null && current.Acked; } }
        internal static bool Available { get { return current != null; } }
        internal static bool Pending { get { return waiting; } }

        internal static void ConfigureSession(string host, int udpPort, string tokenHex, string roomCode)
        {
            ClearSession(prefRoom != roomCode);
            if (Application.platform != RuntimePlatform.Android || udpPort <= 0 || udpPort > 65535 ||
                string.IsNullOrEmpty(host) || string.IsNullOrEmpty(roomCode) || tokenHex == null ||
                tokenHex.Length != 16 || tokenHex == "0000000000000000") return;
            Session s = new Session();
            s.Host = host;
            s.Room = roomCode;
            s.Port = udpPort;
            s.Heartbeat[0] = 0x57;
            s.Heartbeat[1] = 0x56;
            s.Heartbeat[2] = 1;
            const string digits = "0123456789abcdef";
            for (int i = 0; i < 8; ++i)
            {
                int hi = digits.IndexOf(tokenHex[i * 2]), lo = digits.IndexOf(tokenHex[i * 2 + 1]);
                if (hi < 0 || lo < 0) return;
                s.Heartbeat[4 + i] = (byte)((hi << 4) | lo);
            }
            Array.Copy(s.Heartbeat, s.Audio, 16);
            s.Audio[2] = 2;
            s.Audio[15] = 0x81;
            prefRoom = roomCode;
            s.PreferAll = prefAll;
            current = s;
            SpeakerEnabled = PlayerPrefs.GetInt(SpeakerPref, 1) != 0;
            if (prefMic) EnableMic(false);
        }

        internal static void UpdatePhase(bool inLobby, bool inBattle, int mySlot)
        {
            Session s = current;
            if (s == null) return;
            s.Lobby = inLobby && !inBattle;
            int mask = WemobaLanSession.VoiceTeamMask(inBattle);
            bool changed = s.Slot != mySlot || s.TeamMask != mask;
            s.Slot = mySlot;
            s.TeamMask = mask;
            if (changed) s.Mixer.Clear();
            RefreshChannel(s);
        }

        static void RefreshChannel(Session s)
        {
            int channel = s.Lobby && s.PreferAll && !WemobaLanSession.PickingHeroViaNativeUI &&
                WemobaLanSession.RoomHeroSelectSignal == 0 ? 1 : 0;
            if (s.Channel == channel) return;
            s.Channel = channel;
            s.Mixer.Clear();
        }

        internal static void ToggleChannel()
        {
            if (current == null || !current.Lobby) return;
            prefAll = current.PreferAll = !current.PreferAll;
            RefreshChannel(current);
        }

        internal static bool IsMuted(int slot) { return current != null && current.Mixer.IsMuted(slot); }

        internal static void ToggleSlotMute(int slot)
        {
            if (current == null || slot < 0 || slot >= 10 || slot == current.Slot) return;
            bool muted = current.Mixer.Toggle(slot);
            prefMutedMask ^= 1 << slot;
            WemobaLanNativeRoomUI.ShowToast((muted ? "已静音 " : "已取消静音 ") + (slot + 1) + " 号位");
        }

        internal static void ToggleSpeaker()
        {
            if (current == null) return;
            SpeakerEnabled = !SpeakerEnabled;
            PlayerPrefs.SetInt(SpeakerPref, SpeakerEnabled ? 1 : 0);
            PlayerPrefs.Save();
            if (!SpeakerEnabled) WemobaVoiceAndroidAudio.Stop(current, false);
        }

        internal static void ToggleMic()
        {
            if (current == null) return;
            if (MicEnabled || waiting)
            {
                prefMic = MicEnabled = waiting = false;
                WemobaVoiceAndroidAudio.Stop(current, true);
                return;
            }
            prefMic = true;
            EnableMic(true);
        }

        static void EnableMic(bool request)
        {
            MicEnabled = WemobaVoiceAndroidAudio.HasPermission(request);
            waiting = !MicEnabled;
            remainingMs = 20000;
            checkedAt = Environment.TickCount;
        }

        static void CheckPermission(int now)
        {
            if (WemobaVoiceAndroidAudio.HasPermission(false))
            {
                waiting = false;
                MicEnabled = true;
                return;
            }
            remainingMs -= unchecked(now - checkedAt);
            checkedAt = now;
            if (remainingMs > 0) return;
            prefMic = waiting = false;
            WemobaLanNativeRoomUI.ShowToast("请在系统设置中允许录音权限");
        }

        internal static bool IsLocalSpeaking()
        {
            return current != null && current.Capture && unchecked(Environment.TickCount - current.LastLocal) < 250;
        }

        internal static bool IsSlotSpeaking(int slot)
        {
            if (current == null || slot < 0 || slot >= 10) return false;
            return slot == current.Slot ? IsLocalSpeaking() : current.Play && current.Mixer.Speaking(slot);
        }

        internal static void SetPaused(bool value) { SetBackground(value, unfocused); }
        internal static void SetFocus(bool value) { SetBackground(paused, !value); }

        static void SetBackground(bool pause, bool blur)
        {
            bool wasAway = paused || unfocused;
            paused = pause;
            unfocused = blur;
            if (wasAway == (paused || unfocused)) return;
            int now = Environment.TickCount;
            if (!wasAway)
            {
                if (waiting) remainingMs -= unchecked(now - checkedAt);
                Suspend();
            }
            else if (waiting)
            {
                checkedAt = now;
                CheckPermission(now);
            }
        }

        static void Suspend()
        {
            if (current == null) return;
            WemobaVoiceAndroidAudio.Stop(current, true);
            WemobaVoiceAndroidAudio.Stop(current, false);
        }

        internal static void SuspendTransportOnly() { ClearSession(false); }

        internal static void ClearSession(bool clearPreferences)
        {
            if (current != null)
            {
                current.Running = false;
                Suspend();
                current = null;
            }
            MicEnabled = waiting = false;
            if (!clearPreferences) return;
            prefRoom = null;
            prefMic = false;
            prefAll = true;
            prefMutedMask = 0;
        }

        internal static void Shutdown()
        {
            ClearSession(true);
            paused = unfocused = false;
            WemobaVoiceUi.Shutdown();
        }

        internal static void Tick()
        {
            Session s = current;
            if (s != null && (s.Room != WemobaLanSession.RoomCode ||
                WemobaLanSession.MatchEndReported || WemobaLanSession.IsReplayMode))
                ClearSession(true);
            else if (s != null && !WemobaLanSession.Socket.IsConnected)
                SuspendTransportOnly();
            if (paused || unfocused) return;
            if (current != null) Drive(current, Environment.TickCount);
            WemobaVoiceUi.Tick();
        }

        static void Drive(Session s, int now)
        {
            RefreshChannel(s);
            if (waiting && unchecked(now - checkedAt) >= 300) CheckPermission(now);
            if (s.CaptureFailed || s.PlayFailed)
            {
                if (s.CaptureFailed)
                {
                    prefMic = MicEnabled = false;
                    WemobaVoiceAndroidAudio.Stop(s, true);
                }
                if (s.PlayFailed)
                {
                    SpeakerEnabled = false;
                    WemobaVoiceAndroidAudio.Stop(s, false);
                }
                WemobaLanNativeRoomUI.ShowToast("语音设备不可用，请检查权限或音频设备");
            }
            bool active = MicEnabled || SpeakerEnabled;
            if (!active || !(s.Capture || s.Play)) s.WaitSince = now;
            s.Capture = MicEnabled;
            s.Play = SpeakerEnabled;
            if (!active) return;
            if (!s.Running)
            {
                s.Running = true;
                s.LastLocal = unchecked(now - 1000);
                Thread worker = new Thread(Network);
                worker.IsBackground = true;
                worker.Start(s);
            }
            if (s.Acked && unchecked(now - s.LastAck) > 6500) s.Acked = false;
            if (s.Acked) { s.WaitSince = now; s.Warned = false; }
            if (!s.Warned && !UdpAcked && unchecked(now - s.WaitSince) > 5000)
            {
                s.Warned = true;
                WemobaLanNativeRoomUI.ShowToast("语音通道连接中，请检查网络或服务器 " + s.Port + "/UDP 端口", 3f);
            }
            WemobaVoiceAndroidAudio.Tick(s);
        }
    }
}
