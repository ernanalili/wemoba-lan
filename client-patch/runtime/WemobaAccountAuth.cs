using System;
using System.Collections.Generic;
using LitJson;
using MAMI;
using Moba;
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
        private static int avatarId = 15, avatarType = 0, frameId = 1;
        private static long expires;
        private static bool started, prepared, activating;
        private static string message = "";
        private static LoginCtrl owner;
        private static GameObject panel, identity, primaryBtn, secondaryBtn;
        private static UISprite panelBg, divider, solidSource;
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
        public static int CurrentAvatarId { get { return avatarId; } }
        public static int CurrentAvatarType { get { return avatarType; } }
        public static int CurrentFrameId { get { return frameId; } }

        internal static void UpdateCachedProfile(string nick, int avId, int avType, int frId)
        {
            if (!string.IsNullOrEmpty(nick) && !WemobaWordFilter.IsPlaceholderNickname(nick))
            {
                nickname = nick;
                PlayerPrefs.SetString(NickKey, nickname);
            }
            if (avId > 0) avatarId = avId;
            if (avType >= 0 && avType <= 3) avatarType = avType;
            if (frId > 0) frameId = frId;
            PlayerPrefs.Save();
        }

        internal static void HydrateLocalProfile(string serverNick, int avId, int avType, int frId)
        {
            try
            {
                string resolved = (!string.IsNullOrEmpty(serverNick) && !WemobaWordFilter.IsPlaceholderNickname(serverNick))
                    ? serverNick.Trim()
                    : (!string.IsNullOrEmpty(account) ? account : "");
                if (resolved.Length > 0)
                {
                    nickname = resolved;
                    PlayerPrefs.SetString(NickKey, resolved);
                    PlayerPrefs.SetString("godx.local.profile.name", resolved);
                    WemobaLanSession.Nickname = resolved;
                }
                if (avId > 0)
                {
                    avatarId = avId;
                    avatarType = (avType >= 0 && avType <= 3) ? avType : 0;
                    PlayerPrefs.SetInt("godx.local.profile.logo", avatarId);
                    PlayerPrefs.SetInt("godx.local.profile.logo.type", avatarType);
                }
                if (frId > 0)
                {
                    frameId = frId;
                    PlayerPrefs.SetInt("godx.local.profile.frame", frameId);
                }
                PlayerPrefs.Save();
                if (RoleInfoCache.playerBase != null)
                {
                    string prevName = (RoleInfoCache.playerBase.szName != null)
                        ? (GameDataMgr.GetDBString(RoleInfoCache.playerBase.szName) ?? "")
                        : "";
                    int prevLogo = (RoleInfoCache.playerBase.stLogoID != null) ? (int)RoleInfoCache.playerBase.stLogoID.wID : 0;
                    int prevType = (RoleInfoCache.playerBase.stLogoID != null) ? (int)RoleInfoCache.playerBase.stLogoID.bType : 0;
                    int prevFrame = (int)RoleInfoCache.playerBase.wLogoFrameID;

                    GodxLocalProfile.Restore(RoleInfoCache.playerBase);
                    if (RoleInfoCache.playerID != 0UL)
                    {
                        MOBAProtocol.CSSimRole existing;
                        OtherPlayersInfoMgr.s_playerRoleInfoDict.TryGetValue(RoleInfoCache.playerID, out existing);
                        GodxLocalProfile.SelfRole(RoleInfoCache.playerID, existing);
                    }

                    string nextName = (RoleInfoCache.playerBase.szName != null)
                        ? (GameDataMgr.GetDBString(RoleInfoCache.playerBase.szName) ?? "")
                        : "";
                    int nextLogo = (RoleInfoCache.playerBase.stLogoID != null) ? (int)RoleInfoCache.playerBase.stLogoID.wID : 0;
                    int nextType = (RoleInfoCache.playerBase.stLogoID != null) ? (int)RoleInfoCache.playerBase.stLogoID.bType : 0;
                    int nextFrame = (int)RoleInfoCache.playerBase.wLogoFrameID;

                    if (nextName != prevName) Messenger.Broadcast("UI_NameSetSuccess");
                    // Pass false so MainMenuCtrl refreshes avatar silently without showing "头像更换成功" popup!
                    if (nextLogo != prevLogo || nextType != prevType)
                    {
                        WemobaAvatarPickerHelper.RefreshOwnAvatarVisuals();
                        LanHooks.BroadcastTyped1("UI_RoleHeadChange", false);
                    }
                    if (nextFrame != prevFrame || nextLogo != prevLogo || nextType != prevType)
                        Messenger.Broadcast("UI_RoleBorderChange");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[WemobaAuth] HydrateLocalProfile failed: " + ex.Message);
            }
        }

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
                avatarId = LanProtocol.GetInt(data, "avatar_id", 15);
                avatarType = LanProtocol.GetInt(data, "avatar_type", 0);
                frameId = LanProtocol.GetInt(data, "frame_id", 1);
                expires = exp;
                PlayerPrefs.SetString(AccountKey, account);
                PlayerPrefs.SetString(TokenKey, token);
                PlayerPrefs.SetString(ExpKey, expires.ToString());
                PlayerPrefs.SetString(NickKey, nickname);
                PlayerPrefs.SetString(ServerKey, server);
                PlayerPrefs.Save();
                HydrateLocalProfile(nickname, avatarId, avatarType, frameId);
                WemobaBalanceOverlay.Login();
                if (response == MsgType.AUTH_LOGIN_RESP || response == MsgType.AUTH_VERIFY_RESP)
                    WemobaLanSession.QueueActiveRoom(data);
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
            panel.transform.localPosition = new Vector3(0, activating ? -18 : -24, 0);
            if (panelBg != null) panelBg.SetDimensions(584, activating ? 520 : 420);
            title.transform.localPosition = new Vector3(0, activating ? 214 : 158, 0);
            if (divider != null) divider.transform.localPosition = new Vector3(0, activating ? 184 : 126, 0);
            title.text = activating ? "账号激活(注册)" : "账号登录";
            primary.text = activating ? "确定激活" : "登录游戏";
            secondary.text = activating ? "返回登录" : "账号激活(注册)";
            int btnY = activating ? -188 : -142;
            primaryBtn.transform.localPosition = new Vector3(120, btnY, 0);
            secondaryBtn.transform.localPosition = new Vector3(-120, btnY, 0);
            hint.transform.localPosition = new Vector3(0, activating ? -104 : -66, 0);
            fields[0].defaultText = activating ? "后台预置账号" : "账号";
            fields[1].defaultText = activating ? "设置密码（6–64位）" : "密码";
            int firstY = activating ? 134 : 66;
            int stepY = activating ? 60 : 72;
            for (int i = 0; i < fields.Length; i++)
            {
                fields[i].gameObject.SetActive(i < 2 || activating);
                ((BoxCollider)fields[i].GetComponent(typeof(BoxCollider))).enabled = editing;
                fields[i].transform.localPosition = new Vector3(0, firstY - i * stepY, 0);
            }
            bool hasMsg = text.Length != 0;
            hint.color = hasMsg ? new Color(1f, 0.84f, 0.44f, 1f) : new Color(0.72f, 0.78f, 0.88f, 1f);
            hint.text = hasMsg ? text : activating ? "激活码由群主提供，未提供请留空" : "首次登录请先点左下角激活后台预置账号";
        }

        private static void ClearAnchors(GameObject go)
        {
            go.transform.localScale = Vector3.one;
            go.transform.localRotation = Quaternion.identity;
            Component[] rects = go.GetComponents(typeof(UIRect));
            for (int i = 0; i < rects.Length; i++) ((UIRect)rects[i]).SetAnchor((Transform)null);
            Component[] anchors = go.GetComponents(typeof(UIAnchor));
            for (int i = 0; i < anchors.Length; i++) ((UIAnchor)anchors[i]).enabled = false;
        }

        private static UISprite SolidBox(GameObject parent, int x, int y, int width, int height, int depth, Color color)
        {
            if (solidSource == null) return null;
            GameObject go = NGUITools.AddChild(parent, solidSource.gameObject);
            ClearAnchors(go);
            UISprite sp = (UISprite)go.GetComponent(typeof(UISprite));
            sp.rawPivot = UIWidget.Pivot.Center;
            sp.type = UISprite.Type.Sliced;
            sp.color = color;
            sp.SetDimensions(width, height);
            sp.depth = depth;
            go.transform.localPosition = new Vector3(x, y, 0);
            go.SetActive(true);
            return sp;
        }

        private static UILabel Label(GameObject parent, int x, int y, int width, int height, int size, int maxLines)
        {
            GameObject go = NGUITools.AddChild(parent, owner._inputLabel.gameObject);
            ClearAnchors(go);
            UILabel label = (UILabel)go.GetComponent(typeof(UILabel));
            label.rawPivot = UIWidget.Pivot.Center;
            label.alignment = NGUIText.Alignment.Center;
            label.supportEncoding = false;
            label.overflowMethod = UILabel.Overflow.ShrinkContent;
            label.maxLineCount = maxLines;
            label.fontSize = size;
            label.SetDimensions(width, height);
            label.depth = 36;
            go.transform.localPosition = new Vector3(x, y, 0);
            go.SetActive(true);
            return label;
        }

        private static UILabel Button(GameObject parent, int x, int y, UIEventListener.VoidDelegate click, out GameObject buttonGo)
        {
            GameObject go = NGUITools.AddChild(parent, owner.m_devLoginEL.gameObject);
            ClearAnchors(go);
            go.transform.localPosition = new Vector3(x, y, 0);
            ((UIButton)go.GetComponent(typeof(UIButton))).onClick.Clear();
            UIEventListener.Get(go).onClick = click;
            UIWidget hit = (UIWidget)go.GetComponent(typeof(UIWidget));
            hit.SetAnchor((Transform)null);
            hit.rawPivot = UIWidget.Pivot.Center;
            hit.SetDimensions(224, 66);
            hit.depth = 33;
            NGUITools.AddWidgetCollider(go);
            UISprite bg = (UISprite)go.transform.Find("Sprite").GetComponent(typeof(UISprite));
            ClearAnchors(bg.gameObject);
            bg.rawPivot = UIWidget.Pivot.Center;
            bg.transform.localPosition = Vector3.zero;
            bg.SetDimensions(224, 66);
            bg.depth = 34;
            UILabel label = (UILabel)go.transform.Find("Label").GetComponent(typeof(UILabel));
            ClearAnchors(label.gameObject);
            label.rawPivot = UIWidget.Pivot.Center;
            label.alignment = NGUIText.Alignment.Center;
            label.transform.localPosition = Vector3.zero;
            label.SetDimensions(206, 42);
            label.depth = 35;
            label.fontSize = 24;
            go.SetActive(true);
            buttonGo = go;
            return label;
        }

        private static UIInput Input(int index)
        {
            GameObject go = NGUITools.AddChild(panel, owner._input.gameObject);
            ClearAnchors(go);
            UIInput input = (UIInput)go.GetComponent(typeof(UIInput));
            input.savedAs = "";
            input.onSubmit.Clear();
            input.onChange.Clear();
            input.selectOnTab = null;
            input.validation = UIInput.Validation.None;
            input.keyboardType = UIInput.KeyboardType.Default;
            input.activeTextColor = Color.white;
            // Allow one excess character so validation can reject overlong credentials.
            input.characterLimit = index == 0 ? 33 : index == 3 ? 257 : 129;
            input.characterLimitType = UIInput.CharacterLimitType.None;
            input.inputType = index == 1 || index == 2 ? UIInput.InputType.Password : UIInput.InputType.Standard;
            UISprite border = (UISprite)go.GetComponent(typeof(UISprite));
            border.rawPivot = UIWidget.Pivot.Center;
            if (solidSource != null)
            {
                border.atlas = solidSource.atlas;
                border.spriteName = solidSource.spriteName;
                border.type = UISprite.Type.Sliced;
                border.color = new Color(0.08f, 0.10f, 0.15f, 0.96f);
            }
            border.SetDimensions(456, 50);
            border.depth = 32;
            SolidBox(go, 0, 0, 460, 54, 31, new Color(0.42f, 0.52f, 0.68f, 0.85f));
            NGUITools.AddWidgetCollider(go);
            UILabel label = input.label;
            Component[] captions = go.GetComponentsInChildren(typeof(UILabel), true);
            for (int i = 0; i < captions.Length; i++)
                if (captions[i] != label) captions[i].gameObject.SetActive(false);
            ClearAnchors(label.gameObject);
            label.rawPivot = UIWidget.Pivot.Left;
            label.transform.localPosition = new Vector3(-212, 0, 0);
            label.alignment = NGUIText.Alignment.Left;
            label.maxLineCount = 1;
            label.overflowMethod = UILabel.Overflow.ClampContent;
            label.SetDimensions(424, 40);
            label.fontSize = 23;
            label.depth = 34;
            label.color = new Color(0.62f, 0.70f, 0.82f, 1f);
            input.defaultText = index == 2 ? "确认密码" : index == 3 ? "激活码（选填，未提供请留空）" : "";
            input.value = index == 0 ? PlayerPrefs.GetString(AccountKey, "") : "";
            return input;
        }

        private static void Build()
        {
            panel = NGUITools.AddChild(owner.gameObject);
            panel.name = "WemobaAccount";
            panelBg = null;
            solidSource = null;
            UISprite bgSource = null;
            Component[] sprites = owner.m_selectServerUIGO.GetComponentsInChildren(typeof(UISprite), true);
            for (int i = 0; i < sprites.Length; i++)
            {
                UISprite source = (UISprite)sprites[i];
                if (bgSource == null && (source.spriteName == "common_bg_xitong" || source.spriteName == "tanchujiemian_bg"))
                    bgSource = source;
                if (solidSource == null && (source.spriteName == "baikuai" || source.spriteName == "RoleCorps_baikuai"))
                    solidSource = source;
            }
            if (bgSource != null)
            {
                GameObject go = NGUITools.AddChild(panel, bgSource.gameObject);
                ClearAnchors(go);
                panelBg = (UISprite)go.GetComponent(typeof(UISprite));
                panelBg.rawPivot = UIWidget.Pivot.Center;
                panelBg.SetDimensions(584, 420);
                panelBg.depth = 30;
                go.transform.localPosition = Vector3.zero;
                go.SetActive(true);
            }
            title = Label(panel, 0, 158, 480, 44, 30, 1);
            title.color = new Color(1f, 0.93f, 0.76f, 1f);
            divider = SolidBox(panel, 0, 126, 460, 2, 31, new Color(0.86f, 0.72f, 0.42f, 0.35f));
            hint = Label(panel, 0, -66, 512, 46, 20, 2);
            for (int i = 0; i < fields.Length; i++) fields[i] = Input(i);
            primary = Button(panel, 120, -142, Submit, out primaryBtn);
            secondary = Button(panel, -120, -142, SwitchPage, out secondaryBtn);
            identity = NGUITools.AddChild(owner.gameObject);
            identity.name = "WemobaIdentity";
            SolidBox(identity, 0, 214, 610, 76, 30, new Color(0.06f, 0.08f, 0.12f, 0.78f));
            accountLabel = Label(identity, -114, 214, 396, 42, 25, 1);
            accountLabel.color = new Color(1f, 0.95f, 0.84f, 1f);
            GameObject switchBtn;
            Button(identity, 190, 214, SwitchAccount, out switchBtn).text = "注销/切换账号";
        }
    }
}
