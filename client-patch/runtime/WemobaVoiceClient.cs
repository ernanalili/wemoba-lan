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
            internal readonly WemobaVoiceCodec.Mixer Mixer = new WemobaVoiceCodec.Mixer(mutedSlots);
            internal readonly object SendLock = new object();
            internal volatile WemobaVoiceAndroidAudio.Device Recorder, Player;
            internal volatile int TeamMask;
            internal readonly byte[] Audio = new byte[180], Heartbeat = new byte[16];
            internal string Host, Room;
            internal int Port, Sequence;
            internal volatile Socket Transport;
            internal volatile bool Running, Capture, Play, CaptureFailed, PlayFailed, Acked;
            internal volatile int Slot, LastAck, LastLocal;
            internal bool Warned;
            internal int WaitSince;
        }

        static Session current;
        static bool paused, unfocused, waiting;
        static int remainingMs, checkedAt;
        static string prefRoom;
        static bool prefMic;
        static int mutedSlots;
        internal static bool SpeakerEnabled = true;
        internal static bool MicEnabled { get; private set; }
        internal static bool UdpAcked { get { return current != null && current.Acked; } }
        internal static bool Available { get { return current != null; } }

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
            current = s;
            SpeakerEnabled = PlayerPrefs.GetInt(SpeakerPref, 1) != 0;
            if (prefMic) EnableMic(false);
        }

        internal static void UpdatePhase(bool inBattle, int mySlot)
        {
            Session s = current;
            if (s == null) return;
            int mask = WemobaLanSession.VoiceTeamMask(inBattle);
            // Serialize membership changes with the receive check and enqueue.
            lock (s.Mixer)
            {
                if (s.Slot == mySlot && s.TeamMask == mask) return;
                s.Mixer.Clear();
                s.Slot = mySlot;
                s.TeamMask = mask;
            }
        }

        internal static bool CanMute(int slot)
        {
            return current != null && slot >= 0 && slot < 10 && slot != current.Slot &&
                (current.TeamMask & (1 << slot)) != 0 && !WemobaLanSession.IsOnlineSlotAi(slot);
        }

        internal static bool IsMuted(int slot)
        {
            return CanMute(slot) && current.Mixer.IsMuted(slot);
        }

        internal static void ToggleMute(int slot)
        {
            if (!CanMute(slot)) return;
            if (current.Mixer.Toggle(slot)) mutedSlots |= 1 << slot;
            else mutedSlots &= ~(1 << slot);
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
            if (current == null || slot < 0 || slot >= 10 || (current.TeamMask & (1 << slot)) == 0) return false;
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
            mutedSlots = 0;
            prefRoom = null;
            prefMic = false;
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
                WemobaLanSession.IsReplayMode))
                ClearSession(true);
            else if (s != null && !WemobaLanSession.Socket.IsConnected)
                SuspendTransportOnly();
            if (paused || unfocused) return;
            if (current != null) Drive(current, Environment.TickCount);
            WemobaVoiceUi.Tick();
        }

        internal static void PauseCaptureForSpeech()
        {
            if (current != null) WemobaVoiceAndroidAudio.Stop(current, true);
        }

        static void Drive(Session s, int now)
        {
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
            bool capture = MicEnabled && !WemobaSpeechToText.UsingMic &&
                !WemobaLanSession.MatchEndReported && !WemobaLanSession.HasResultRoom;
            if (s.Capture && !capture) WemobaVoiceAndroidAudio.Stop(s, true);
            bool active = capture || SpeakerEnabled;
            if (!active || !(s.Capture || s.Play)) s.WaitSince = now;
            s.Capture = capture;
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
