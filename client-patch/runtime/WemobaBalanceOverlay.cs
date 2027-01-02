using System;
using System.IO;
using System.Text;
using LitJson;
using Moba;
using UnityEngine;
using WemobaSecurity;

namespace WemobaLan
{
    public static class WemobaBalanceOverlay
    {
        private static GameDataMgr tdr, skills;
        private static WWW request;
        private static string scope = "", requesting = "", activeSha = "";
        private static int rev;
        private static float next, deadline;
        private static bool idle, loaded;

        // Android's File.renameTo uses rename(2) for files on the same volume.
        private static IntPtr Required(IntPtr value)
        {
            if (AndroidJNI.ExceptionOccurred() != IntPtr.Zero)
            {
                AndroidJNI.ExceptionClear();
                throw new IOException("java.io.File exception");
            }
            if (value == IntPtr.Zero) throw new IOException("java.io.File unavailable");
            return value;
        }

        private static void Rename(string source, string destination)
        {
            if (AndroidJNI.PushLocalFrame(12) != 0) throw new IOException("JNI local frame");
            try
            {
                IntPtr file = Required(AndroidJNI.FindClass("java/io/File"));
                IntPtr ctor = Required(AndroidJNI.GetMethodID(file, "<init>", "(Ljava/lang/String;)V"));
                IntPtr rename = Required(AndroidJNI.GetMethodID(file, "renameTo", "(Ljava/io/File;)Z"));
                jvalue[] args = new jvalue[1];
                args[0].l = Required(AndroidJNI.NewStringUTF(source));
                IntPtr from = Required(AndroidJNI.NewObject(file, ctor, args));
                args[0].l = Required(AndroidJNI.NewStringUTF(destination));
                args[0].l = Required(AndroidJNI.NewObject(file, ctor, args));
                bool ok = AndroidJNI.CallBooleanMethod(from, rename, args);
                Required(file);
                if (!ok) throw new IOException("rename failed");
            }
            finally { AndroidJNI.PopLocalFrame(IntPtr.Zero); }
        }

        private static string Cache
        {
            get { return Path.Combine(Path.Combine(Application.persistentDataPath, "wemoba_overlay"), "balance_patch.json"); }
        }

        private static string Endpoint()
        {
            Type boot = Type.GetType("WemobaHotfix.WemobaHotfixBoot, WemobaHotfixBoot", false);
            if (boot != null)
            {
                string url = ((string)boot.GetField("BakedHotfixBaseUrl").GetValue(null) ?? string.Empty).TrimEnd('/');
                if (url.EndsWith("/hotfix", StringComparison.OrdinalIgnoreCase)) return url + "/balance";
            }
            return "http://" + WemobaLanSession.ServerHost + ":19103/hotfix/balance";
        }

        public static void TdrReady(GameDataMgr dm)
        {
            tdr = dm;
            loaded = false;
            ColdStart();
        }

        public static void SkillsReady(GameDataMgr dm)
        {
            skills = dm;
            if (tdr == dm) WemobaSkillDescriptions.RebuildAll(dm);
            ColdStart();
        }

        private static void ColdStart()
        {
            if (loaded || tdr == null || skills != tdr || BattleUitls.CurrentBattle != null ||
                WemobaLanSession.IsOfficialRankedMatch()) return;
            loaded = true;
            rev = 0;
            activeSha = "";
            WemobaDataOverlay.SetBalanceHash(0, "");
            WemobaLanSession.LoadPrefsIfNeeded();
            scope = PlayerPrefs.GetString("Wemoba_Auth_Server_v1", "") + "/" + PlayerPrefs.GetString("Wemoba_Auth_Account_v1", "");
            if (PlayerPrefs.GetString("Wemoba_Auth_Token_v1", "").Length == 0 || !File.Exists(Cache)) return;
            string raw;
            try { raw = File.ReadAllText(Cache); }
            catch (IOException ex) { Debug.LogWarning("[Balance] cache read " + ex.Message); return; }
            if (raw.StartsWith(Prefix(scope), StringComparison.Ordinal)) Accept(raw, false);
        }

        private static string Prefix(string owner)
        {
            return "{\"scope\":\"" + WemobaSha256.Hex(Encoding.UTF8.GetBytes(owner)) + "\",";
        }

        private static void Accept(string raw, bool save)
        {
            if (BattleUitls.CurrentBattle != null) throw new InvalidOperationException("Balance update during battle");
            // The endpoint sends the canonical patch verbatim as the last JSON field.
            int start = raw.IndexOf(",\"patch\":", StringComparison.Ordinal);
            if (start < 0 || raw.Length < start + 12 || !raw.EndsWith("}", StringComparison.Ordinal))
            {
                Debug.LogError("[Balance] incomplete envelope");
                return;
            }
            string body = raw.Substring(start + 9, raw.Length - start - 10);
            JsonData msg;
            try { msg = JsonMapper.ToObject(raw); }
            catch (JsonException ex) { Debug.LogError("[Balance] invalid JSON " + ex.Message); return; }
            if (msg == null || !LanProtocol.HasKey(msg, "ok") || !msg["ok"].IsBoolean ||
                !LanProtocol.HasKey(msg, "rev") || !msg["rev"].IsInt ||
                !LanProtocol.HasKey(msg, "sha256") || !msg["sha256"].IsString ||
                !LanProtocol.HasKey(msg, "patch"))
            {
                Debug.LogError("[Balance] invalid envelope fields");
                return;
            }
            string sha = (string)msg["sha256"];
            int version = (int)msg["rev"];
            if (!(bool)msg["ok"] || version < 0 || !msg["patch"].IsObject ||
                (body == "{}" ? sha != "" : version == 0 || sha != WemobaSha256.Hex(Encoding.UTF8.GetBytes(body))))
            {
                Debug.LogError("[Balance] invalid revision or SHA-256");
                return;
            }
            if (version != rev || activeSha != sha)
            {
                WemobaBalanceTables.Apply(tdr, msg["patch"]);
                WemobaSkillDescriptions.RebuildAll(tdr);
                rev = version;
                activeSha = sha;
                WemobaDataOverlay.SetBalanceHash(rev, sha);
            }
            if (!save) return;
            string file = Cache;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllBytes(file + ".tmp", Encoding.UTF8.GetBytes(Prefix(scope) + raw.Substring(1)));
                Rename(file + ".tmp", file);
            }
            catch (IOException ex) { Debug.LogError("[Balance] cache write " + ex.Message); }
        }

        private static float loginDeadline;
        internal static bool WaitingForLoginFetch
        {
            get { return loginDeadline > Time.realtimeSinceStartup; }
        }

        public static void Login()
        {
            if (request != null) request.Dispose();
            request = null;
            loginDeadline = Time.realtimeSinceStartup + 4f;
            idle = false;
            Tick();
        }

        public static void Tick()
        {
            if (BattleUitls.CurrentBattle != null || WemobaLanSession.IsOnlineGame || WemobaLanSession.IsOnlineRoom)
            {
                idle = false;
                return;
            }
            WemobaBalanceTables.SyncMode();
            if (WemobaLanSession.IsOfficialRankedMatch()) return;
            ColdStart();
            if (!loaded || !WemobaAccountAuth.IsLoggedIn) { idle = false; return; }
            float now = Time.realtimeSinceStartup;
            if (!idle)
            {
                string owner = WemobaLanSession.ServerHost + ":" + WemobaLanSession.ServerPort + "/" + WemobaAccountAuth.CurrentAccount;
                if (scope != owner)
                {
                    if (activeSha != "")
                    {
                        WemobaBalanceTables.Apply(tdr, null);
                        WemobaSkillDescriptions.RebuildAll(tdr);
                    }
                    WemobaDataOverlay.SetBalanceHash(0, "");
                    rev = 0;
                    activeSha = "";
                    scope = owner;
                }
                idle = true;
                next = 0;
            }
            if (request != null)
            {
                if (!request.isDone)
                {
                    if (now < deadline) return;
                    Debug.LogWarning("[Balance] request timeout");
                    request.Dispose();
                    request = null;
                    return;
                }
                WWW finished = request;
                request = null;
                try
                {
                    if (scope != requesting) return;
                    if (!string.IsNullOrEmpty(finished.error))
                    {
                        if (finished.error.IndexOf("304", StringComparison.Ordinal) < 0)
                            Debug.LogWarning("[Balance] HTTP " + finished.error);
                        return;
                    }
                    byte[] bytes = finished.bytes;
                    if (bytes != null && bytes.Length > 0) Accept(Encoding.UTF8.GetString(bytes), true);
                }
                finally
                {
                    if (scope == requesting) loginDeadline = 0f;
                    finished.Dispose();
                }
                return;
            }
            if (now < next) return;
            next = now + 60f;
            deadline = now + 10f;
            requesting = scope;
            // Same GET-only flattened header overload as WemobaHotfixBoot.
            WWW pending = (WWW)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(WWW));
            pending.InitWWW(Endpoint() + "?rev=" + rev, null, new string[] { "Authorization", "Bearer " + WemobaAccountAuth.CurrentToken });
            request = pending;
        }
    }
}
