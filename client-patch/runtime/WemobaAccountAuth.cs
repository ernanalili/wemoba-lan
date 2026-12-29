using System;
using System.Collections.Generic;
using LitJson;
using MAMI;
using UnityEngine;

namespace WemobaLan
{
    public static class WemobaAccountAuth
    {
        private static readonly string AccountKey = "Wemoba_Auth_Account_v1";
        private static readonly string TokenKey = "Wemoba_Auth_Token_v1";
        private static readonly string ExpKey = "Wemoba_Auth_ExpMs_v1";
        private static readonly string NickKey = "Wemoba_Auth_Nickname_v1";
        private static readonly string ServerKey = "Wemoba_Auth_Server_v1";
        private static string account = "", token = "", nickname = "", server = "";
        private static long expires;
        private static bool started, prepared, activating;
        private static string message = "";
        private static LoginCtrl owner;
        private static GameObject panel, identity;
        private static UILabel title, hint, primary, secondary, accountLabel;
        private static readonly UIInput[] fields = new UIInput[4];

        // Isolated short connection. WemobaLanSocket owns the connect, send and receive workers.
        private static readonly WemobaLanSocket socket = new WemobaLanSocket();
        private static readonly List<RawWirePacket> replies = new List<RawWirePacket>();
        private static byte[] outgoing;
        private static byte expected;
        private static float deadline;

        private static string Endpoint { get { return WemobaLanSession.ServerHost + ":" + WemobaLanSession.ServerPort; } }
        public static bool IsLoggedIn { get { return token.Length != 0 && expires > LanProtocol.NowUnixMs() && server == Endpoint; } }
        public static string CurrentAccount { get { return account; } }
        public static string CurrentToken { get { return token; } }
        public static string CurrentNickname { get { return nickname; } }

        public static void Logout()
        {
            started = true;
            StopRequest();
            WemobaLanSession.DisconnectAccount();
            account = token = nickname = server = "";
            expires = 0;
            prepared = activating = false;
            PlayerPrefs.DeleteKey(TokenKey);
            PlayerPrefs.DeleteKey(ExpKey);
            PlayerPrefs.DeleteKey(NickKey);
            PlayerPrefs.DeleteKey(ServerKey);
            PlayerPrefs.Save();
            if (owner != null)
            {
                owner._input.value = "";
                owner._inputLabel.text = "";
                if (owner.m_enterGameUIGO.activeSelf) owner.m_rollSpriteGO.SetActive(false);
                ClearSecrets();
            }
            Show("");
        }

        private static void VerifySaved()
        {
            started = true;
            WemobaLanSession.LoadPrefsIfNeeded();
            string saved = PlayerPrefs.GetString(TokenKey, "");
            if (saved.Length == 0) return;
            long exp;
            if (!long.TryParse(PlayerPrefs.GetString(ExpKey, ""), out exp) || exp <= LanProtocol.NowUnixMs()
                || PlayerPrefs.GetString(ServerKey, Endpoint) != Endpoint)
            {
                Logout();
                Show("登录已过期或服务器已切换，请重新登录");
                return;
            }
            JsonData request = new JsonData();
            request["token"] = saved;
            Begin(MsgType.AUTH_VERIFY_REQ, MsgType.AUTH_VERIFY_RESP, request);
        }

        private static void Begin(byte type, byte response, JsonData data)
        {
            WemobaClientSecurity.Attach(data);
            outgoing = LanProtocol.EncodeJsonWireFrame(type, data);
            expected = response;
            deadline = Time.realtimeSinceStartup + 15f;
            server = Endpoint;
            socket.ConnectAsync(WemobaLanSession.ServerHost, WemobaLanSession.ServerPort);
            Show(response == MsgType.AUTH_VERIFY_RESP ? "正在验证登录信息…" : "正在连接服务器…");
        }

        private static void StopRequest()
        {
            socket.Disconnect();
            expected = 0;
            outgoing = null;
            replies.Clear();
        }

        private static void Poll()
        {
            if (server != Endpoint || Time.realtimeSinceStartup >= deadline)
            {
                StopRequest();
                Show("服务器已切换或连接超时，请重新登录");
                return;
            }
            if (outgoing != null && socket.IsConnected && socket.TrySendRawFrame(outgoing))
                outgoing = null;
            if (socket.DrainPackets(replies, 1) != 0)
            {
                RawWirePacket packet = replies[0];
                byte response = expected;
                StopRequest();
                JsonData data = LanProtocol.ParseJson(packet.Payload);
                if (packet.MsgType != response || !LanProtocol.GetBool(data, "ok", false))
                {
                    if (response == MsgType.AUTH_VERIFY_RESP) Logout();
                    Show(LanProtocol.GetString(data, "message", "认证失败，请重新登录"));
                    return;
                }
                string id = LanProtocol.GetString(data, "account", "");
                string ticket = LanProtocol.GetString(data, "token", "");
                long exp = LanProtocol.GetLong(data, "expires_at_ms", 0);
                if (!ValidAccount(id) || ticket.Length == 0 || exp <= LanProtocol.NowUnixMs())
                {
                    Logout();
                    Show("服务器返回的登录信息无效或已过期");
                    return;
                }
                account = id;
                token = ticket;
                nickname = LanProtocol.GetString(data, "nickname", "");
                expires = exp;
                PlayerPrefs.SetString(AccountKey, account);
                PlayerPrefs.SetString(TokenKey, token);
                PlayerPrefs.SetString(ExpKey, expires.ToString());
                PlayerPrefs.SetString(NickKey, nickname);
                PlayerPrefs.SetString(ServerKey, server);
                PlayerPrefs.Save();
                WemobaLanSession.Nickname = nickname;
                activating = false;
                fields[0].value = account;
                ClearSecrets();
                Show("登录成功，正在初始化…");
            }
            else if (!socket.IsConnecting && !socket.IsConnected)
            {
                StopRequest();
                Show("无法连接认证服务器，请检查网络后重试");
            }
        }

        private static bool ValidAccount(string id)
        {
            if (id.Length < 4 || id.Length > 32) return false;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' ||
                      c >= '0' && c <= '9' || c == '_' || c == '.' || c == '-')) return false;
            }
            return true;
        }

        private static void Submit(GameObject go)
        {
            if (!started || expected != 0 || IsLoggedIn) return;
            string id = fields[0].value;
            string password = fields[1].value;
            if (!ValidAccount(id)) { Show("账号须为 4–32 位英文、数字或 _ . -"); return; }
            int length = password.Length;
            for (int i = 1; i < password.Length; i++)
                if (password[i - 1] >= 0xd800 && password[i - 1] <= 0xdbff &&
                    password[i] >= 0xdc00 && password[i] <= 0xdfff) length--;
            if (length < 6 || length > 64) { Show("密码须为 6–64 位"); return; }
            if (activating && password != fields[2].value) { Show("两次输入的密码不一致"); return; }
            JsonData data = new JsonData();
            data["account"] = id;
            data["password"] = password;
            if (activating)
            {
                if (fields[3].value.Length > 256) { Show("激活码过长"); return; }
                if (fields[3].value.Length != 0) data["claim_code"] = fields[3].value;
                Begin(MsgType.AUTH_ACTIVATE_REQ, MsgType.AUTH_ACTIVATE_RESP, data);
            }
            else Begin(MsgType.AUTH_LOGIN_REQ, MsgType.AUTH_LOGIN_RESP, data);
            ClearSecrets();
        }

        private static void ClearSecrets()
        {
            for (int i = 1; i < fields.Length; i++) fields[i].value = "";
        }

        private static void SwitchPage(GameObject go)
        {
            if (!started || expected != 0 || IsLoggedIn) return;
            activating = !activating;
            ClearSecrets();
            Show("");
        }

        private static void SwitchAccount(GameObject go)
        {
            LoginMgr.Logout();
        }

        // Awake and prepareLoign both call init -> returnToLoginUI before the first login.
        public static void ReturnToLogin(LoginCtrl ctrl)
        {
            if (prepared) Logout();
            Refresh(ctrl);
        }

        public static void Refresh(LoginCtrl ctrl)
        {
            ctrl.m_guestLoginBtnGO.SetActive(false);
            ctrl.m_weixinLoginBtnGO.SetActive(false);
            ctrl.m_qqLoginBtnGO.SetActive(false);
            ctrl.m_devLoginBtnGO.SetActive(false);
            ctrl.m_returnToLoginUIEL.gameObject.SetActive(false);
            if (owner != ctrl)
            {
                if (prepared) Logout();
                owner = ctrl;
                Build();
            }
            Show(message);
        }

        public static void Tick(LoginCtrl ctrl)
        {
            if (ctrl != owner) return;
            if (!started) VerifySaved();
            if (expected != 0) Poll();
            if (token.Length == 0) return;
            if (!IsLoggedIn)
            {
                Logout();
                Show("登录已过期，请重新登录");
                return;
            }
            if (!prepared && CoreEntry.m_isInited && !ctrl.m_rollSpriteGO.activeSelf)
                ctrl.OnDevMode();
        }

        public static bool Prepare(LoginCtrl ctrl)
        {
            if (ctrl != owner || !IsLoggedIn || prepared || !CoreEntry.m_isInited || ctrl.m_rollSpriteGO.activeSelf)
                return false;
            prepared = true;
            CoreEntry.memoryServerMgr.OpenId = account;
            ctrl._input.value = account;
            ctrl._inputLabel.text = account;
            return true;
        }

        // Login success can arrive after the player has switched back to the login form.
        public static bool CanEnterLobby()
        {
            return prepared && IsLoggedIn && CoreEntry.memoryServerMgr.OpenId == account;
        }

        public static bool Enter(LoginCtrl ctrl)
        {
            if (owner != ctrl || !prepared || !IsLoggedIn)
            {
                if (token.Length != 0 && !IsLoggedIn) Logout();
                Show("请先登录账号");
                return false;
            }
            CoreEntry.memoryServerMgr.OpenId = account;
            return true;
        }

        private static void Show(string text)
        {
            message = text;
            if (owner == null) return;
            bool ready = prepared && IsLoggedIn;
            bool editing = expected == 0 && token.Length == 0;
            owner.m_enterGameUIGO.SetActive(ready);
            if (!ready) owner.m_selectServerUIGO.SetActive(false);
            panel.SetActive(!ready);
            identity.SetActive(ready);
            accountLabel.text = "账号  " + account;
            title.text = activating ? "账号激活(注册)" : "账号登录";
            primary.text = activating ? "确定激活" : "登录游戏";
            secondary.text = activating ? "取消" : "账号激活(注册)";
            fields[0].defaultText = activating ? "后台预置账号" : "账号";
            fields[1].defaultText = activating ? "设置密码" : "密码";
            for (int i = 0; i < fields.Length; i++)
            {
                fields[i].gameObject.SetActive(i < 2 || activating);
                ((BoxCollider)fields[i].GetComponent(typeof(BoxCollider))).enabled = editing;
                fields[i].transform.localPosition = new Vector3(0, (activating ? 106 : 69) - i * 62, 0);
            }
            hint.text = text.Length != 0 ? text : activating ? "激活码由群主提供，未提供请留空" : "首次登录请先激活后台预置账号";
        }

        private static UILabel Label(GameObject parent, int x, int y, int width, int size)
        {
            GameObject go = NGUITools.AddChild(parent, owner._inputLabel.gameObject);
            UILabel label = (UILabel)go.GetComponent(typeof(UILabel));
            label.rawPivot = UIWidget.Pivot.Center;
            label.alignment = NGUIText.Alignment.Center;
            label.supportEncoding = false;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.maxLineCount = 1;
            label.fontSize = size;
            label.SetDimensions(width, 42);
            label.depth = 35;
            go.transform.localPosition = new Vector3(x, y, 0);
            return label;
        }

        private static UILabel Button(GameObject parent, int x, int y, UIEventListener.VoidDelegate click)
        {
            GameObject go = NGUITools.AddChild(parent, owner.m_devLoginEL.gameObject);
            go.transform.localPosition = new Vector3(x, y, 0);
            ((UIButton)go.GetComponent(typeof(UIButton))).onClick.Clear();
            UIEventListener.Get(go).onClick = click;
            UIWidget hit = (UIWidget)go.GetComponent(typeof(UIWidget));
            hit.SetDimensions(224, 66);
            hit.depth = 32;
            NGUITools.AddWidgetCollider(go);
            UISprite bg = (UISprite)go.transform.Find("Sprite").GetComponent(typeof(UISprite));
            bg.SetDimensions(224, 66);
            bg.depth = 33;
            UILabel label = (UILabel)go.transform.Find("Label").GetComponent(typeof(UILabel));
            label.SetDimensions(206, 42);
            label.depth = 34;
            label.fontSize = 24;
            go.SetActive(true);
            return label;
        }

        private static UIInput Input(int index)
        {
            GameObject go = NGUITools.AddChild(panel, owner._input.gameObject);
            UIInput input = (UIInput)go.GetComponent(typeof(UIInput));
            input.savedAs = "";
            input.onSubmit.Clear();
            input.onChange.Clear();
            input.selectOnTab = null;
            input.validation = UIInput.Validation.None;
            input.keyboardType = UIInput.KeyboardType.Default;
            // Allow one excess character so validation can reject overlong credentials.
            input.characterLimit = index == 0 ? 33 : index == 3 ? 257 : 129;
            input.characterLimitType = UIInput.CharacterLimitType.None;
            input.inputType = index == 1 || index == 2 ? UIInput.InputType.Password : UIInput.InputType.Standard;
            UISprite border = (UISprite)go.GetComponent(typeof(UISprite));
            border.rawPivot = UIWidget.Pivot.Center;
            border.SetDimensions(456, 54);
            border.depth = 31;
            NGUITools.AddWidgetCollider(go);
            UILabel label = input.label;
            Component[] captions = go.GetComponentsInChildren(typeof(UILabel), true);
            for (int i = 0; i < captions.Length; i++)
                if (captions[i] != label) captions[i].gameObject.SetActive(false);
            label.rawPivot = UIWidget.Pivot.Left;
            label.transform.localPosition = new Vector3(-211, 0, 0);
            label.alignment = NGUIText.Alignment.Left;
            label.maxLineCount = 1;
            label.overflowMethod = UILabel.Overflow.ClampContent;
            label.SetDimensions(422, 42);
            label.fontSize = 23;
            label.depth = 32;
            label.color = new Color(0.76f, 0.82f, 0.91f);
            input.defaultText = index == 2 ? "确认密码" : index == 3 ? "激活码（选填）" : "";
            input.value = index == 0 ? PlayerPrefs.GetString(AccountKey, "") : "";
            return input;
        }

        private static void Build()
        {
            panel = NGUITools.AddChild(owner.gameObject);
            panel.name = "WemobaAccount";
            Component[] sprites = owner.m_selectServerUIGO.GetComponentsInChildren(typeof(UISprite), true);
            for (int i = 0; i < sprites.Length; i++)
            {
                UISprite source = (UISprite)sprites[i];
                if (source.spriteName != "common_bg_xitong" && source.spriteName != "tanchujiemian_bg") continue;
                GameObject go = NGUITools.AddChild(panel, source.gameObject);
                UISprite background = (UISprite)go.GetComponent(typeof(UISprite));
                background.SetDimensions(584, 480);
                background.depth = 30;
                go.SetActive(true);
                break;
            }
            title = Label(panel, 0, 176, 470, 31);
            hint = Label(panel, 0, -130, 492, 20);
            for (int i = 0; i < fields.Length; i++) fields[i] = Input(i);
            primary = Button(panel, 120, -182, Submit);
            secondary = Button(panel, -120, -182, SwitchPage);
            identity = NGUITools.AddChild(owner.gameObject);
            identity.name = "WemobaIdentity";
            accountLabel = Label(identity, -114, 214, 415, 25);
            Button(identity, 220, 214, SwitchAccount).text = "注销/切换账号";
        }
    }
}
