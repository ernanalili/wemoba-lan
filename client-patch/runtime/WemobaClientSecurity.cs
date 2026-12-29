using System;
using System.Reflection;
using System.Text;
using LitJson;
using UnityEngine;
using WemobaSecurity;

namespace WemobaLan
{
    internal static class WemobaClientSecurity
    {
        private static string signature;
        private static readonly jvalue[] Empty = new jvalue[0];

        internal static void Attach(JsonData request)
        {
            bool android = Application.platform == RuntimePlatform.Android;
            request["device_id"] = DeviceId(android);
            if (signature == null) signature = android ? ReadAndroid(true) : "";
            if (signature.Length != 0) request["apk_sig_sha256"] = signature;
        }

        private static string DeviceId(bool android)
        {
            const string key = "Wemoba_Device_Id_v1";
            string id = PlayerPrefs.GetString(key, "");
            if (id.Length == 32 || id.Length == 64)
            {
                int i = 0;
                while (i < id.Length && "0123456789abcdef".IndexOf(id[i]) >= 0) i++;
                if (i == id.Length) return id;
            }

            // The shipped UnityEngine.dll strips this getter on some builds.
            PropertyInfo property = typeof(SystemInfo).GetProperty("deviceUniqueIdentifier", BindingFlags.Static | BindingFlags.Public);
            string unique = property == null ? "" : (string)property.GetValue(null, null);
            string secure = android ? ReadAndroid(false) : "";
            string source = secure.Length == 0 ? unique : secure + "|" + unique + "|" + SystemInfo.deviceModel;
            id = string.IsNullOrEmpty(source) || source.Trim('0', '-').Length == 0
                ? Guid.NewGuid().ToString("N") : WemobaSha256.Hex(Encoding.UTF8.GetBytes(source));
            PlayerPrefs.SetString(key, id);
            PlayerPrefs.Save();
            return id;
        }

        private static bool ClearException()
        {
            IntPtr error = AndroidJNI.ExceptionOccurred();
            if (error == IntPtr.Zero) return false;
            AndroidJNI.ExceptionClear();
            AndroidJNI.DeleteLocalRef(error);
            return true;
        }

        private static IntPtr Checked(IntPtr value)
        {
            return ClearException() ? IntPtr.Zero : value;
        }

        private static IntPtr Call(IntPtr obj, string name, string sig, jvalue[] args)
        {
            if (obj == IntPtr.Zero) return IntPtr.Zero;
            IntPtr cls = Checked(AndroidJNI.GetObjectClass(obj));
            if (cls == IntPtr.Zero) return IntPtr.Zero;
            IntPtr method = Checked(AndroidJNI.GetMethodID(cls, name, sig));
            return method == IntPtr.Zero ? IntPtr.Zero : Checked(AndroidJNI.CallObjectMethod(obj, method, args));
        }

        private static IntPtr Field(IntPtr obj, string name, string sig)
        {
            IntPtr cls = Checked(AndroidJNI.GetObjectClass(obj));
            if (cls == IntPtr.Zero) return IntPtr.Zero;
            IntPtr field = Checked(AndroidJNI.GetFieldID(cls, name, sig));
            return field == IntPtr.Zero ? IntPtr.Zero : Checked(AndroidJNI.GetObjectField(obj, field));
        }

        private static string ReadAndroid(bool certificate)
        {
            // A local frame owns every class, object, array and string, including early returns.
            if (AndroidJNI.PushLocalFrame(40) != 0)
            {
                ClearException();
                return "";
            }
            try
            {
                IntPtr player = Checked(AndroidJNI.FindClass("com/unity3d/player/UnityPlayer"));
                if (player == IntPtr.Zero) return "";
                IntPtr field = Checked(AndroidJNI.GetStaticFieldID(player, "currentActivity", "Landroid/app/Activity;"));
                if (field == IntPtr.Zero) return "";
                IntPtr activity = Checked(AndroidJNI.GetStaticObjectField(player, field));
                if (activity == IntPtr.Zero) return "";
                if (certificate) return Certificate(activity);

                IntPtr secure = Checked(AndroidJNI.FindClass("android/provider/Settings$Secure"));
                if (secure == IntPtr.Zero) return "";
                IntPtr get = Checked(AndroidJNI.GetStaticMethodID(secure, "getString",
                    "(Landroid/content/ContentResolver;Ljava/lang/String;)Ljava/lang/String;"));
                if (get == IntPtr.Zero) return "";
                jvalue[] args = new jvalue[2];
                args[0].l = Call(activity, "getContentResolver", "()Landroid/content/ContentResolver;", Empty);
                args[1].l = Checked(AndroidJNI.NewStringUTF("android_id"));
                if (args[0].l == IntPtr.Zero || args[1].l == IntPtr.Zero) return "";
                string id = AndroidJNI.CallStaticStringMethod(secure, get, args);
                return ClearException() || id == null ? "" : id;
            }
            finally
            {
                ClearException();
                AndroidJNI.PopLocalFrame(IntPtr.Zero);
            }
        }

        private static IntPtr First(IntPtr array)
        {
            if (array == IntPtr.Zero) return IntPtr.Zero;
            int count = AndroidJNI.GetArrayLength(array);
            return ClearException() || count == 0 ? IntPtr.Zero : Checked(AndroidJNI.GetObjectArrayElement(array, 0));
        }

        private static string Certificate(IntPtr activity)
        {
            IntPtr version = Checked(AndroidJNI.FindClass("android/os/Build$VERSION"));
            if (version == IntPtr.Zero) return "";
            IntPtr sdk = Checked(AndroidJNI.GetStaticFieldID(version, "SDK_INT", "I"));
            if (sdk == IntPtr.Zero) return "";
            bool modern = AndroidJNI.GetStaticIntField(version, sdk) >= 28;
            if (ClearException()) return "";
            IntPtr pm = Call(activity, "getPackageManager", "()Landroid/content/pm/PackageManager;", Empty);
            jvalue[] args = new jvalue[2];
            args[0].l = Call(activity, "getPackageName", "()Ljava/lang/String;", Empty);
            if (args[0].l == IntPtr.Zero) return "";
            args[1].i = modern ? 0x08000000 : 64;
            IntPtr info = Call(pm, "getPackageInfo", "(Ljava/lang/String;I)Landroid/content/pm/PackageInfo;", args);
            if (info == IntPtr.Zero) return "";
            const string signatures = "[Landroid/content/pm/Signature;";
            IntPtr signer;
            if (modern)
            {
                IntPtr signing = Field(info, "signingInfo", "Landroid/content/pm/SigningInfo;");
                signer = First(Call(signing, "getApkContentsSigners", "()" + signatures, Empty));
                if (signer == IntPtr.Zero)
                    signer = First(Call(signing, "getSigningCertificateHistory", "()" + signatures, Empty));
            }
            else signer = First(Field(info, "signatures", signatures));
            IntPtr bytes = Call(signer, "toByteArray", "()[B", Empty);
            if (bytes == IntPtr.Zero) return "";
            byte[] der = AndroidJNI.FromByteArray(bytes);
            return ClearException() || der == null || der.Length == 0 ? "" : WemobaSha256.Hex(der);
        }
    }
}
