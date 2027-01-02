using System;
using System.Threading;
using UnityEngine;
using J = UnityEngine.AndroidJNI;
using Session = WemobaLan.WemobaVoiceClient.Session;

namespace WemobaLan
{
    internal static class WemobaVoiceAndroidAudio
    {
        const int Samples = WemobaVoiceCodec.Samples;
        const string Permission = "android.permission.RECORD_AUDIO";
        static readonly jvalue[] Empty = new jvalue[0];
        static readonly IntPtr None = IntPtr.Zero;
        static Thread recorder, player;

        internal sealed class JniFailure : Exception { }

        internal static bool ClearException()
        {
            IntPtr error = J.ExceptionOccurred();
            if (error == None) return false;
            J.ExceptionClear();
            J.DeleteLocalRef(error);
            return true;
        }

        internal static IntPtr Check(IntPtr p)
        {
            if (ClearException() || p == None) throw new JniFailure();
            return p;
        }

        internal static void CheckCall()
        {
            if (ClearException()) throw new JniFailure();
        }

        internal static IntPtr Method(IntPtr cls, string name, string sig)
        {
            return Check(J.GetMethodID(cls, name, sig));
        }

        internal static IntPtr Activity()
        {
            IntPtr unity = Check(J.FindClass("com/unity3d/player/UnityPlayer"));
            IntPtr field = Check(J.GetStaticFieldID(unity, "currentActivity", "Landroid/app/Activity;"));
            return Check(J.GetStaticObjectField(unity, field));
        }

        // All short-lived activity, class, string, proxy and array refs belong to this frame.
        internal static bool HasPermission(bool request)
        {
            if (Application.platform != RuntimePlatform.Android) return false;
            if (J.PushLocalFrame(16) != 0) { ClearException(); return false; }
            try
            {
                IntPtr version = Check(J.FindClass("android/os/Build$VERSION"));
                IntPtr sdk = Check(J.GetStaticFieldID(version, "SDK_INT", "I"));
                int level = J.GetStaticIntField(version, sdk);
                CheckCall();
                if (level < 23) return true;
                IntPtr activity = Activity(), cls = Check(J.GetObjectClass(activity));
                jvalue[] args = new jvalue[1];
                args[0].l = Check(J.NewStringUTF(Permission));
                int result = J.CallIntMethod(activity, Method(cls, "checkSelfPermission", "(Ljava/lang/String;)I"), args);
                CheckCall();
                if (result == 0) return true;
                if (request)
                {
                    args[0].l = Check(AndroidJNIHelper.CreateJavaRunnable(new AndroidJavaRunnable(RequestOnUiThread)));
                    J.CallVoidMethod(activity, Method(cls, "runOnUiThread", "(Ljava/lang/Runnable;)V"), args);
                    CheckCall();
                }
                return false;
            }
            catch (JniFailure) { Debug.LogWarning("[Voice] Android permission check failed"); return false; }
            finally { J.PopLocalFrame(None); }
        }

        static void RequestOnUiThread()
        {
            if (J.PushLocalFrame(16) != 0) { ClearException(); return; }
            try
            {
                IntPtr activity = Activity(), cls = Check(J.GetObjectClass(activity));
                jvalue[] args = new jvalue[2];
                args[0].l = Check(J.NewObjectArray(1, Check(J.FindClass("java/lang/String")), Check(J.NewStringUTF(Permission))));
                args[1].i = 9104;
                J.CallVoidMethod(activity, Method(cls, "requestPermissions", "([Ljava/lang/String;I)V"), args);
                CheckCall();
            }
            catch (JniFailure) { Debug.LogWarning("[Voice] Android requestPermissions failed"); }
            finally { J.PopLocalFrame(None); }
        }

        // Each start gets a distinct generation. A delayed interrupt can only stop its own handle.
        internal sealed class Device
        {
            internal Session Owner;
            internal bool Record;
            internal IntPtr Handle;
            internal bool Active
            {
                get { return Record ? Owner.Capture && Owner.Recorder == this : Owner.Play && Owner.Player == this; }
            }
        }

        internal static bool RecorderIdle { get { return recorder == null || !recorder.IsAlive; } }

        internal static void Tick(Session s)
        {
            if (s.Capture && !s.CaptureFailed && (recorder == null || !recorder.IsAlive))
                recorder = Start(s, true);
            if (s.Play && !s.PlayFailed && (player == null || !player.IsAlive))
                player = Start(s, false);
        }

        static Thread Start(Session s, bool record)
        {
            Device d = new Device();
            d.Owner = s;
            d.Record = record;
            if (record) s.Recorder = d;
            else s.Player = d;
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Start(d);
            return t;
        }

        internal static void Stop(Session s, bool record)
        {
            Device d;
            lock (s)
            {
                d = record ? s.Recorder : s.Player;
                if (record) { s.Capture = s.CaptureFailed = false; s.Recorder = null; }
                else { s.Play = s.PlayFailed = false; s.Player = null; }
            }
            if (!record) s.Mixer.Clear();
            if (d == null) return;
            Thread t = new Thread(Interrupt);
            t.IsBackground = true;
            t.Start(d);
        }

        static void Interrupt(object state)
        {
            Device d = (Device)state;
            if (J.AttachCurrentThread() != 0) { Debug.LogWarning("[Voice] Cannot attach audio stop thread"); return; }
            try { lock (d) StopHandle(d); }
            finally { J.DetachCurrentThread(); }
        }

        static void StopHandle(Device d)
        {
            if (d.Handle == None) return;
            if (!d.Record)
            {
                CleanupCall(d.Handle, "pause");
                CleanupCall(d.Handle, "flush");
            }
            CleanupCall(d.Handle, "stop");
            d.Handle = None;
        }

        static void CleanupCall(IntPtr obj, string name)
        {
            if (obj == None) return;
            IntPtr cls = J.GetObjectClass(obj);
            if (ClearException() || cls == None) return;
            IntPtr id = J.GetMethodID(cls, name, "()V");
            if (!ClearException() && id != None) J.CallVoidMethod(obj, id, Empty);
            ClearException();
            J.DeleteLocalRef(cls);
        }

        static IntPtr Effect(string name, int sessionId)
        {
            IntPtr effect = None;
            try
            {
                string path = "android/media/audiofx/" + name;
                IntPtr cls = Check(J.FindClass(path));
                IntPtr available = Check(J.GetStaticMethodID(cls, "isAvailable", "()Z"));
                bool supported = J.CallStaticBooleanMethod(cls, available, Empty);
                CheckCall();
                if (!supported) return None;
                jvalue[] args = new jvalue[1];
                args[0].i = sessionId;
                IntPtr create = Check(J.GetStaticMethodID(cls, "create", "(I)L" + path + ";"));
                effect = Check(J.CallStaticObjectMethod(cls, create, args));
                args[0].z = true;
                int status = J.CallIntMethod(effect, Method(cls, "setEnabled", "(Z)I"), args);
                CheckCall();
                if (status == 0) return effect;
            }
            catch (JniFailure) { Debug.LogWarning("[Voice] Unavailable audio effect " + name); }
            CleanupCall(effect, "release");
            return None;
        }

        static IntPtr Create(IntPtr cls, bool record)
        {
            jvalue[] format = new jvalue[3];
            format[0].i = 16000;
            format[1].i = record ? 16 : 4;
            format[2].i = 2;
            int min = J.CallStaticIntMethod(cls, Check(J.GetStaticMethodID(cls, "getMinBufferSize", "(III)I")), format);
            if (ClearException() || min <= 0) throw new JniFailure();
            jvalue[] args = new jvalue[record ? 5 : 6];
            args[0].i = record ? 7 : 3;
            Array.Copy(format, 0, args, 1, 3);
            args[4].i = record ? Math.Max(min, Samples * 4) : Math.Max(min, Samples * 8);
            if (!record) args[5].i = 1;
            return Check(J.NewObject(cls, Method(cls, "<init>", record ? "(IIIII)V" : "(IIIIII)V"), args));
        }

        static void Run(object state)
        {
            Device d = (Device)state;
            Session s = d.Owner;
            bool record = d.Record, attached = false, frame = false;
            IntPtr device = None, handle = None;
            IntPtr[] effects = new IntPtr[3];
            try
            {
                attached = J.AttachCurrentThread() == 0;
                if (!attached) throw new JniFailure();
                frame = J.PushLocalFrame(40) == 0;
                if (!frame) { ClearException(); throw new JniFailure(); }
                IntPtr cls = Check(J.FindClass(record ? "android/media/AudioRecord" : "android/media/AudioTrack"));
                device = Create(cls, record);
                int ready = J.CallIntMethod(device, Method(cls, "getState", "()I"), Empty);
                if (ClearException() || ready != 1) throw new JniFailure();
                if (record)
                {
                    int id = J.CallIntMethod(device, Method(cls, "getAudioSessionId", "()I"), Empty);
                    CheckCall();
                    effects[0] = Effect("AcousticEchoCanceler", id);
                    effects[1] = Effect("NoiseSuppressor", id);
                    effects[2] = Effect("AutomaticGainControl", id);
                }
                if (!d.Active) return;
                handle = Check(J.NewGlobalRef(device));
                J.CallVoidMethod(device, Method(cls, record ? "startRecording" : "play", "()V"), Empty);
                CheckCall();
                lock (d) d.Handle = handle;
                if (record) Read(d, cls, device);
                else Write(d, cls, device);
            }
            catch (JniFailure)
            {
                lock (s)
                {
                    if (d.Active && record) s.CaptureFailed = true;
                    if (d.Active && !record) s.PlayFailed = true;
                }
            }
            finally
            {
                lock (d) StopHandle(d);
                for (int i = 0; i < effects.Length; ++i) CleanupCall(effects[i], "release");
                CleanupCall(device, "release");
                if (handle != None) J.DeleteGlobalRef(handle);
                if (frame) J.PopLocalFrame(None);
                if (attached) J.DetachCurrentThread();
            }
        }

        static void Read(Device d, IntPtr cls, IntPtr device)
        {
            IntPtr read = Method(cls, "read", "([SII)I");
            jvalue[] args = new jvalue[3];
            IntPtr local = Check(J.NewShortArray(Samples));
            args[0].l = Check(J.NewGlobalRef(local));
            J.DeleteLocalRef(local);
            try
            {
                int offset = 0, tail = 0;
                while (d.Active)
                {
                    args[1].i = offset;
                    args[2].i = Samples - offset;
                    int n = J.CallIntMethod(device, read, args);
                    if (ClearException() || n <= 0) throw new JniFailure();
                    offset += n;
                    if (offset < Samples) continue;
                    offset = 0;
                    short[] pcm = J.FromShortArray(args[0].l);
                    if (ClearException() || pcm == null) throw new JniFailure();
                    if (WemobaVoiceCodec.Active(pcm, ref tail)) WemobaVoiceClient.SendAudio(d.Owner, d, pcm);
                }
            }
            finally { J.DeleteGlobalRef(args[0].l); }
        }

        static void Write(Device d, IntPtr cls, IntPtr device)
        {
            IntPtr write = Method(cls, "write", "([SII)I");
            jvalue[] args = new jvalue[3];
            short[] pcm = new short[Samples];
            int nextDeadline = Environment.TickCount;
            while (d.Active)
            {
                if (!d.Owner.Mixer.MixNextFrame(pcm))
                {
                    Thread.Sleep(10);
                    nextDeadline = Environment.TickCount;
                    continue;
                }
                args[0].l = Check(J.ToShortArray(pcm));
                try
                {
                    int offset = 0;
                    while (offset < Samples && d.Active)
                    {
                        args[1].i = offset;
                        args[2].i = Samples - offset;
                        int n = J.CallIntMethod(device, write, args);
                        if (ClearException() || n <= 0) throw new JniFailure();
                        offset += n;
                    }
                }
                finally { J.DeleteLocalRef(args[0].l); }
                nextDeadline = unchecked(nextDeadline + 20);
                int now = Environment.TickCount;
                int remaining = unchecked(nextDeadline - now);
                if (remaining < -60) nextDeadline = now;
                if (remaining > 0) Thread.Sleep(remaining);
            }
        }
    }
}
