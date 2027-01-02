using System;
using UnityEngine;
using J = UnityEngine.AndroidJNI;
using Audio = WemobaLan.WemobaVoiceAndroidAudio;

namespace WemobaLan
{
    internal static class WemobaSpeechToText
    {
        const string Fallback = "当前机型未提供系统语音识别，请点键盘语音键输入";
        static readonly jvalue[] Empty = new jvalue[0];
        static UIInput target;
        static Listener listener, releasing;
        static int destroyAttempts;
        static float nextDestroyAttempt;
        static bool destroyPosted;
        static float deadline, nextPermissionCheck;
        static bool pending;
        internal static bool UsingMic { get; private set; }

        internal static bool ListeningTo(UIInput input) { return pending && target == input; }

        // PVPType01 has a separate inline sender. Reserve 48 units inside the old
        // field bounds, keeping its left edge and the native send/face controls fixed.
        internal static void AttachRoom(UIInput input, bool online)
        {
            if (input == null || input.label == null) return;
            Transform existing = input.transform.Find("WemobaSpeech");
            if ((existing != null && existing.gameObject.activeSelf) == online) return;
            UISprite field = input.GetComponent(typeof(UISprite)) as UISprite;
            int shift = online ? 24 : -24;
            field.width -= shift * 2;
            input.label.width -= shift * 2;
            input.transform.localPosition -= Vector3.right * shift;
            input.label.transform.localPosition += Vector3.right * shift;
            NGUITools.UpdateWidgetCollider(input.gameObject);
            GameObject speech = WemobaLanNativeRoomUI.ActionButton(input.gameObject, "WemobaSpeech",
                "说", 42, 42, 21, Begin, input.label.depth + 2);
            speech.transform.localPosition = new Vector3(field.width * .5f + 26, 0, 0);
            speech.SetActive(online);
        }

        internal static void Attach(UIInput input)
        {
            if (input == null || input.label == null) return;
            GameObject button = WemobaLanNativeRoomUI.ActionButton(input.gameObject, "WemobaSpeech",
                "语音", 64, 38, 19, Begin, input.label.depth + 2);
            Vector3[] corners = input.label.worldCorners;
            Vector3 right = input.transform.InverseTransformPoint((corners[2] + corners[3]) * .5f);
            button.transform.localPosition = input is BattleChatSender
                ? new Vector3(right.x + 46f, right.y, 0)
                : new Vector3(right.x - 34f, right.y + 59f, 0);
        }

        static void Begin(GameObject button)
        {
            if (pending || releasing != null || (!WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame)) return;
            target = button.transform.parent.GetComponent(typeof(UIInput)) as UIInput;
            if (target == null) return;
            pending = true;
            if (Application.platform != RuntimePlatform.Android || !Available())
            {
                Finish(null, Fallback);
                return;
            }
            deadline = Time.realtimeSinceStartup + 20f;
            nextPermissionCheck = Time.realtimeSinceStartup + .3f;
            if (Audio.HasPermission(true)) TakeMic();
        }

        static void TakeMic()
        {
            UsingMic = true;
            WemobaVoiceClient.PauseCaptureForSpeech();
            deadline = Time.realtimeSinceStartup + 15f;
            WemobaLanNativeRoomUI.ShowToast("请说话，识别后可编辑发送");
        }

        internal static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (releasing != null)
            {
                if (releasing.Destroyed)
                {
                    releasing = null;
                    UsingMic = false;
                }
                else if (!destroyPosted && now >= nextDestroyAttempt)
                    ScheduleDestroy();
                return;
            }
            if (!pending) return;
            if (target == null || !target.gameObject.activeInHierarchy ||
                (!WemobaLanSession.IsOnlineRoom && !WemobaLanSession.IsOnlineGame))
            {
                target = null;
                Finish(null, null);
                return;
            }
            if (listener != null && listener.Done)
            {
                Finish(listener.Result, listener.Error);
                return;
            }
            if (now >= deadline)
            {
                Finish(null, UsingMic ? "识别超时，请重试" : "请允许录音权限或使用键盘语音键");
                return;
            }
            if (!UsingMic)
            {
                if (now < nextPermissionCheck) return;
                nextPermissionCheck = now + .3f;
                if (Audio.HasPermission(false)) TakeMic();
                return;
            }
            if (listener != null || !Audio.RecorderIdle) return;
            try
            {
                listener = new Listener();
                if (!Post(listener.Start))
                {
                    listener = null;
                    Finish(null, Fallback);
                }
            }
            catch (AndroidJavaException) { listener = null; Finish(null, Fallback); }
        }

        static void ScheduleDestroy()
        {
            if (Post(releasing.Destroy)) { destroyPosted = true; return; }
            nextDestroyAttempt = Time.realtimeSinceStartup + .2f;
            if (++destroyAttempts < 4) return;
            destroyPosted = true;
            Debug.LogWarning("[Speech] UI dispatch failed after three retries, awaiting main looper cleanup");
        }

        static void Finish(string text, string message)
        {
            Listener old = listener;
            listener = null;
            pending = false;
            if (old != null && !old.Destroyed)
            {
                old.Cancelled = true;
                releasing = old;
                destroyAttempts = 0;
                destroyPosted = false;
                ScheduleDestroy();
            }
            else UsingMic = false;
            UIInput input = target;
            target = null;
            if (input == null || !input.gameObject.activeInHierarchy) return;
            if (message != null) WemobaLanNativeRoomUI.ShowToast(message);
            if (!string.IsNullOrEmpty(text))
            {
                input.characterLimit = 120;
                input.value = WemobaLanSession.LimitChatText(input.value + text.Trim());
            }
            BattleChatSender battle = input as BattleChatSender;
            if (battle != null) WemobaBattleChatGuard.FocusSender(battle);
            else input.isSelected = true;
        }

        static bool Available()
        {
            if (J.PushLocalFrame(12) != 0) { Audio.ClearException(); return false; }
            try
            {
                IntPtr cls = Audio.Check(J.FindClass("android/speech/SpeechRecognizer"));
                IntPtr method = Audio.Check(J.GetStaticMethodID(cls, "isRecognitionAvailable", "(Landroid/content/Context;)Z"));
                jvalue[] args = new jvalue[1];
                args[0].l = Audio.Activity();
                bool available = J.CallStaticBooleanMethod(cls, method, args);
                Audio.CheckCall();
                return available;
            }
            catch (Audio.JniFailure) { return false; }
            finally { J.PopLocalFrame(IntPtr.Zero); }
        }

        static bool Post(AndroidJavaRunnable task)
        {
            if (J.PushLocalFrame(12) != 0) { Audio.ClearException(); return false; }
            try
            {
                IntPtr activity = Audio.Activity();
                jvalue[] args = new jvalue[1];
                args[0].l = Audio.Check(AndroidJNIHelper.CreateJavaRunnable(task));
                J.CallVoidMethod(activity, Audio.Method(Audio.Check(J.GetObjectClass(activity)),
                    "runOnUiThread", "(Ljava/lang/Runnable;)V"), args);
                Audio.CheckCall();
                return true;
            }
            catch (Audio.JniFailure) { return false; }
            catch (AndroidJavaException) { return false; }
            finally { J.PopLocalFrame(IntPtr.Zero); }
        }

        // Each Android callback belongs to one request. Publish only managed strings to Unity.
        sealed class Listener : AndroidJavaProxy
        {
            internal volatile bool Done, Cancelled, Destroyed;
            internal string Result, Error;
            IntPtr recognizer, destroy;
            bool destroying;

            internal Listener() : base("android.speech.RecognitionListener") { }

            // Arm a UI-thread deadline before creating the global reference. This
            // still fires if UnityPlayer.currentActivity disappears during teardown.
            void ArmCleanup()
            {
                IntPtr cls = Audio.Check(J.FindClass("android/os/Handler"));
                IntPtr handler = Audio.Check(J.NewObject(cls, Audio.Method(cls, "<init>", "()V"), Empty));
                jvalue[] args = new jvalue[2];
                args[0].l = Audio.Check(AndroidJNIHelper.CreateJavaRunnable(new AndroidJavaRunnable(Timeout)));
                args[1].j = 15000L;
                bool posted = J.CallBooleanMethod(handler, Audio.Method(cls, "postDelayed",
                    "(Ljava/lang/Runnable;J)Z"), args);
                Audio.CheckCall();
                if (!posted) throw new Audio.JniFailure();
            }

            void Timeout()
            {
                if (!Destroyed) Complete(null, "识别超时，请重试");
            }

            internal void Start()
            {
                if (Cancelled) { Destroy(); return; }
                if (J.PushLocalFrame(32) != 0) { Audio.ClearException(); Complete(null, Fallback); return; }
                try
                {
                    ArmCleanup();
                    IntPtr cls = Audio.Check(J.FindClass("android/speech/SpeechRecognizer"));
                    destroy = Audio.Method(cls, "destroy", "()V");
                    IntPtr create = Audio.Check(J.GetStaticMethodID(cls, "createSpeechRecognizer",
                        "(Landroid/content/Context;)Landroid/speech/SpeechRecognizer;"));
                    jvalue[] one = new jvalue[1];
                    one[0].l = Audio.Activity();
                    recognizer = Audio.Check(J.NewGlobalRef(Audio.Check(J.CallStaticObjectMethod(cls, create, one))));
                    one[0].l = Audio.Check(AndroidJNIHelper.CreateJavaProxy(this));
                    J.CallVoidMethod(recognizer, Audio.Method(cls, "setRecognitionListener",
                        "(Landroid/speech/RecognitionListener;)V"), one);
                    Audio.CheckCall();
                    IntPtr intentClass = Audio.Check(J.FindClass("android/content/Intent"));
                    one[0].l = Audio.Check(J.NewStringUTF("android.speech.action.RECOGNIZE_SPEECH"));
                    IntPtr intent = Audio.Check(J.NewObject(intentClass, Audio.Method(intentClass, "<init>", "(Ljava/lang/String;)V"), one));
                    jvalue[] pair = new jvalue[2];
                    IntPtr putString = Audio.Method(intentClass, "putExtra",
                        "(Ljava/lang/String;Ljava/lang/String;)Landroid/content/Intent;");
                    pair[0].l = Audio.Check(J.NewStringUTF("android.speech.extra.LANGUAGE_MODEL"));
                    pair[1].l = Audio.Check(J.NewStringUTF("free_form"));
                    Audio.Check(J.CallObjectMethod(intent, putString, pair));
                    pair[0].l = Audio.Check(J.NewStringUTF("android.speech.extra.LANGUAGE"));
                    pair[1].l = Audio.Check(J.NewStringUTF("zh-CN"));
                    Audio.Check(J.CallObjectMethod(intent, putString, pair));
                    pair[0].l = Audio.Check(J.NewStringUTF("android.speech.extra.PARTIAL_RESULTS"));
                    pair[1].z = true;
                    Audio.Check(J.CallObjectMethod(intent, Audio.Method(intentClass, "putExtra",
                        "(Ljava/lang/String;Z)Landroid/content/Intent;"), pair));
                    one[0].l = intent;
                    J.CallVoidMethod(recognizer, Audio.Method(cls, "startListening", "(Landroid/content/Intent;)V"), one);
                    Audio.CheckCall();
                }
                catch (Audio.JniFailure) { Complete(null, Fallback); }
                catch (AndroidJavaException) { Complete(null, Fallback); }
                finally { J.PopLocalFrame(IntPtr.Zero); }
            }

            public override AndroidJavaObject Invoke(string methodName, AndroidJavaObject[] args)
            {
                if (Cancelled || Done || destroying || Destroyed) return null;
                if (methodName == "onError") Complete(null, "语音识别失败，请重试或使用键盘语音键");
                if (methodName != "onResults") return null;
                if (args == null || args.Length == 0 || args[0] == null)
                {
                    Complete(null, "没有听清，请重试");
                    return null;
                }
                try
                {
                    jvalue[] one = new jvalue[1];
                    one[0].l = Audio.Check(J.NewStringUTF("results_recognition"));
                    IntPtr list = Audio.Check(J.CallObjectMethod(args[0].GetRawObject(),
                        Audio.Method(args[0].GetRawClass(), "getStringArrayList", "(Ljava/lang/String;)Ljava/util/ArrayList;"), one));
                    one[0] = new jvalue();
                    IntPtr first = Audio.Check(J.CallObjectMethod(list,
                        Audio.Method(Audio.Check(J.GetObjectClass(list)), "get", "(I)Ljava/lang/Object;"), one));
                    string text = J.GetStringUTFChars(first);
                    Audio.CheckCall();
                    Complete(text, string.IsNullOrEmpty(text) ? "没有听清，请重试" : null);
                }
                catch (Audio.JniFailure) { Complete(null, "没有听清，请重试"); }
                return null;
            }

            void Complete(string text, string message)
            {
                Result = text;
                Error = message;
                Destroy();
                Done = true;
            }

            internal void Destroy()
            {
                if (Destroyed || destroying) return;
                destroying = true;
                IntPtr handle = recognizer;
                if (handle != IntPtr.Zero)
                {
                    recognizer = IntPtr.Zero;
                    try
                    {
                        J.CallVoidMethod(handle, destroy, Empty);
                        if (Audio.ClearException()) Debug.LogWarning("[Speech] destroy failed");
                    }
                    finally { J.DeleteGlobalRef(handle); }
                }
                Destroyed = true;
            }
        }
    }
}
