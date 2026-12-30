using System;
using System.Collections.Generic;
using LitJson;
using MAMI;
using Moba;
using UnityEngine;

namespace WemobaLan
{
    internal static class WemobaSocialPanel
    {
        private static readonly Color navy = new Color(.16f,.32f,.52f,1f);
        private static readonly Color teal = new Color(.12f,.64f,.69f,1f);
        private static readonly Color gold = new Color(1f,.84f,.47f,1f);
        private static readonly string[] keys = { "state","points","wins","kills" };
        private static readonly string[] tabs = { "全服好友","段位榜","胜场榜","击杀榜" };
        private static readonly UILabel[] rows = new UILabel[6], actions = new UILabel[6], filters = new UILabel[4];
        private static readonly string[] ids = new string[6];
        private static readonly Queue<JsonData> inbox = new Queue<JsonData>();
        private static GameObject root, panel, popup;
        private static UILabel entry, title, footer, prompt, back, more;
        private static int tab, page, pages, detailPage, seconds;
        private static bool heroes;
        private static JsonData detail, invitation;
        private static string selected = "";
        private static float nextBind;
        internal static bool Visible { get { return panel != null && panel.activeInHierarchy; } }

        private static GameObject Layer(GameObject parent, string name, int depth)
        {
            GameObject go = NGUITools.AddChild(parent);
            go.name = name;
            ((UIPanel)go.AddComponent(typeof(UIPanel))).depth = depth;
            return go;
        }

        private static UILabel Button(GameObject parent, string id, int x, int y, int w, int h, string text, Color color)
        {
            UIWidget bg;
            UILabel label;
            WemobaHomeThemeDrawer.CreateDrawerButton(parent,id,x,y,w,h,color,text,21,12,parent.layer,Click,out bg,out label);
            return label;
        }

        private static UILabel Text(GameObject parent, int y, int w, int h, int size)
        {
            return WemobaHomeThemeDrawer.CreateLabel(parent,"Caption",0,y,w,h,size,"",gold,NGUIText.Alignment.Center,15,parent.layer);
        }

        private static void Card(GameObject parent, int width, int height)
        {
            UIWidget mask = WemobaHomeThemeDrawer.CreatePanelSurface(parent,"Shade",0,0,3200,1600,
                new Color(.02f,.04f,.09f,.82f),1,parent.layer);
            BoxCollider block = (BoxCollider)mask.gameObject.AddComponent(typeof(BoxCollider));
            block.size = new Vector3(3200,1600,2);
            WemobaHomeThemeDrawer.CreatePanelSurface(parent,"Card",0,0,width,height,Color.white,3,parent.layer);
        }

        internal static void Attach(Component anchor)
        {
            if (anchor == null || root != null) return;
            UIRoot ui = WemobaLanNativeRoomUI.FindParentUIRoot(anchor.transform);
            if (ui == null) return;
            WemobaHomeThemeDrawer.HarvestFont(anchor.gameObject);
            WemobaHomeThemeDrawer.EnsureWhiteTex();
            root = Layer(ui.gameObject,"Social",5400);
            entry = Button(root,"friends",460,166,148,49,"好友 · 排行",teal);
            panel = Layer(root,"Directory",5401);
            Card(panel,1020,568);
            title = Text(panel,240,706,50,23);
            Button(panel,"close",435,241,110,46,"关闭",navy);
            Button(panel,"self",-433,241,118,46,"我的战绩",teal);
            for (int i = 0; i < 4; i++)
                filters[i] = Button(panel,"tab"+i,-354+i*236,181,226,44,tabs[i],navy);
            for (int i = 0; i < 6; i++)
            {
                rows[i] = Button(panel,"row"+i,-64,121-i*60,816,56,"",navy);
                rows[i].alignment = NGUIText.Alignment.Left;
                rows[i].fontSize = 19;
                rows[i].maxLineCount = 2;
                actions[i] = Button(panel,"act"+i,415,121-i*60,116,50,"详情",teal);
            }
            back = Button(panel,"back",-406,-239,140,44,"上一页",navy);
            more = Button(panel,"more",406,-239,140,44,"下一页",navy);
            footer = Text(panel,-239,655,46,19);
            panel.SetActive(false);
            popup = Layer(root,"Invitation",5402);
            Card(popup,680,274);
            prompt = Text(popup,43,624,134,26);
            Button(popup,"accept",138,-74,230,58,"接受并进房",teal);
            Button(popup,"decline",-138,-74,230,58,"暂不加入",navy);
            popup.SetActive(false);
        }

        internal static void Reset()
        {
            Suspend();
            if (root != null) UnityEngine.Object.Destroy(root);
            root = panel = popup = null;
        }

        internal static void Suspend()
        {
            if (root != null && root.activeSelf) root.SetActive(false);
            if (panel != null && panel.activeSelf) panel.SetActive(false);
            if (popup != null && popup.activeSelf) popup.SetActive(false);
            inbox.Clear();
            invitation = detail = null;
        }

        internal static void Disconnected()
        {
            if (Visible) Loading();
        }

        internal static void Tick(float now)
        {
            if (now >= nextBind)
            {
                nextBind = now + .75f;
                if (root == null)
                {
                    Attach(WemobaLanNativeRoomUI.ActiveTeamPanel);
                    if (root == null) Attach(UnityEngine.Object.FindObjectOfType(typeof(MainEntryCtrl)) as MainEntryCtrl);
                }
                WemobaSocialNative.BindNative();
            }
            if (root == null) return;
            if (!root.activeSelf) root.SetActive(true);
            string caption = WemobaLanSession.IsOnlineRoom ? "邀请好友" : "好友 · 排行";
            if (entry.text != caption)
            {
                entry.text = caption;
                entry.transform.parent.localPosition = new Vector3(460,WemobaLanSession.IsOnlineRoom ? 266 : 166,0);
            }
            if (invitation == null && inbox.Count > 0)
            {
                invitation = inbox.Dequeue();
                seconds = -1;
                popup.SetActive(true);
            }
            if (invitation == null) return;
            int left = Mathf.CeilToInt((float)(int)invitation["until"] - now);
            if (left <= 0)
            {
                popup.SetActive(false);
                invitation = null;
                WemobaLanNativeRoomUI.ShowToast("组队邀请已过期");
            }
            else if (seconds != left)
            {
                seconds = left;
                prompt.text = (WemobaLanSession.IsOnlineRoom ? "接受将离开当前房间\n" : "")+(string)invitation["nickname"]+"  ("+(string)invitation["account"]+") 邀请你组队\n"+
                    (string)invitation["mode"]+"    房间 "+(string)invitation["room"]+"    剩余 "+left+" 秒";
            }
        }

        internal static void Invitation(JsonData d)
        {
            d["until"] = Mathf.FloorToInt(Time.realtimeSinceStartup) + (int)d["ttl"];
            if (inbox.Count >= 5) WemobaSocial.Decline((string)d["token"]);
            else inbox.Enqueue(d);
        }

        private static void Toggle(UILabel label, bool visible) { label.transform.parent.gameObject.SetActive(visible); }
        private static void Loading()
        {
            for (int i = 0; i < 6; i++) { Toggle(rows[i],false); Toggle(actions[i],false); }
            Toggle(back,false);
            Toggle(more,false);
            Toggle(filters[3],selected.Length==0);
            title.text = WemobaSocial.Ready ? "正在同步联机资料…" : "社交服务连接中…";
            footer.text = "";
        }

        internal static void OpenProfile(string id)
        {
            if (root != null) Open(0,0,id);
        }

        private static void Open(int index, int start, string account)
        {
            tab = index;
            page = start;
            selected = account;
            detailPage = 0;
            heroes = false;
            detail = null;
            panel.SetActive(true);
            Loading();
            for (int i = 0; i < 4; i++)
            {
                filters[i].text = account.Length == 0 ? tabs[i] : (i==0 ? "返回列表" : i==1 ? "最近战绩" : i==2 ? "英雄统计" : "邀请组队");
                filters[i].color = account.Length == 0 && i==tab ? gold : Color.white;
            }
            WemobaSocial.Query(keys[index],start,account);
        }

        private static string Stats(JsonData row)
        {
            int games = (int)row["games"], wins = (int)row["wins"];
            return games+" 场  "+wins+" 胜  "+(games==0 ? "0" : (100.0*wins/games).ToString("0.#"))+"%";
        }

        private static string Rank(JsonData row)
        {
            int points = (int)row["points"];
            MobaResDBMeta.PVPRankDesc desc = BattleServerLogicCtrl.GetCurRankDesc(points);
            string tier = desc == null ? "未定级" : GameDataMgr.GetDBString(desc.szRankName);
            return tier+" "+points+" 分";
        }

        private static string Date(JsonData row, string field)
        {
            long ms = LanProtocol.GetLong(row,field,0);
            if (ms == 0) return "暂无记录";
            return new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime().ToString("MM-dd HH:mm");
        }

        internal static string Status(JsonData row)
        {
            int state = (int)row["state"];
            if (state==0) return "离线 · "+Date(row,"last");
            if (state==1) return "在线 · 大厅";
            if (state==3) return "对局中 · "+(string)row["mode"];
            return "房间 "+(string)row["room"]+" · "+(string)row["mode"]+"  "+row["count"]+"/"+row["capacity"];
        }

        private static string Kda(JsonData row) { return row["kills"]+"/"+row["deaths"]+"/"+row["assists"]; }

        internal static void List(JsonData d)
        {
            if (selected.Length != 0) return;
            page = (int)d["page"];
            int total = (int)d["total"];
            pages = Math.Max(1,(total+5)/6);
            JsonData list = d["rows"];
            title.text = tabs[tab]+"  ·  "+total+" 人     我  "+Rank(d["me"])+"    "+Stats(d["me"]);
            for (int i = 0; i < 6; i++)
            {
                bool show = i < list.Count;
                Toggle(rows[i],show);
                Toggle(actions[i],show);
                if (!show) continue;
                JsonData r = list[i];
                ids[i] = (string)r["account"];
                rows[i].text = "   "+(tab==0 ? "" : "#"+(page*6+i+1)+"   ")+(string)r["nickname"]+"  ·  "+ids[i]+"      "+Status(r)+
                    "\n   "+Rank(r)+"      "+Stats(r)+"      击杀 / 死亡 / 助攻  "+Kda(r)+"     MVP "+r["mvp"];
                actions[i].text = WemobaSocial.CanInvite(r) ? "邀请" : "详情";
            }
            footer.text = (page+1)+" / "+pages+"     "+(total==0 ? "暂无其他注册玩家" : "点玩家查看资料和最近 20 场联机战绩");
            Toggle(back,page>0);
            Toggle(more,page+1<pages);
        }

        internal static void Profile(JsonData d)
        {
            detail = d;
            JsonData r = d["row"], list = d[heroes ? "heroes" : "history"];
            title.text = (string)r["nickname"]+" · "+(string)r["account"]+"    "+Rank(r)+"   "+Stats(r)+"\n"+Status(r)+"    K/D/A "+Kda(r)+"    MVP "+r["mvp"];
            pages = Math.Max(1,(list.Count+5)/6);
            detailPage = Math.Min(detailPage,pages-1);
            for (int i = 0; i < 6; i++)
            {
                int j = 6*detailPage+i;
                Toggle(rows[i],j<list.Count);
                Toggle(actions[i],false);
                if (j>=list.Count) continue;
                JsonData h = list[j];
                string hero = ActorDataBase.GetRoleName((int)h["hero"]);
                rows[i].text = "   "+hero+"     "+(heroes ? Stats(h)+"    MVP "+h["mvp"] :
                    Date(h,"at")+"    "+(string)h["mode"]+"    "+((bool)h["win"] ? "胜利" : "失利")+
                    "   "+h["seconds"]+" 秒   积分 "+h["delta"]+((bool)h["mvp"] ? "  MVP" : ""))+"      K/D/A "+Kda(h);
            }
            filters[1].color = heroes ? Color.white : gold;
            filters[2].color = heroes ? gold : Color.white;
            Toggle(filters[3],WemobaSocial.CanInvite(r));
            footer.text = list.Count==0 ? "暂无已核验的联机战绩" : (detailPage+1)+" / "+pages+"    "+(heroes ? "英雄使用统计" : "最近联机战绩");
            Toggle(back,detailPage>0);
            Toggle(more,detailPage+1<pages);
        }

        private static void Click(GameObject go)
        {
            string name = go.name;
            if (name=="accept" || name=="decline")
            {
                JsonData invite = invitation;
                invitation = null;
                popup.SetActive(false);
                if (invite == null) return;
                if (name=="decline") WemobaSocial.Decline((string)invite["token"]);
                else
                {
                    panel.SetActive(false);
                    WemobaLanSession.JoinWithInvite((string)invite["room"],(string)invite["token"]);
                }
                return;
            }
            if (name=="close") { panel.SetActive(false); return; }
            if (name=="friends") { Open(0,0,""); return; }
            if (name=="self") { Open(tab,page,WemobaSocial.Account); return; }
            if (name=="back" || name=="more")
            {
                int offset = name=="back" ? -1 : 1;
                if (selected.Length==0) Open(tab,Math.Max(0,page+offset),"");
                else if (detail!=null) { detailPage+=offset; Profile(detail); }
                return;
            }
            int i = name[name.Length-1]-'0';
            if (name.StartsWith("tab"))
            {
                if (selected.Length==0) Open(i,0,"");
                else if (i==0) Open(tab,page,"");
                else if (i==3) WemobaSocial.Invite(selected);
                else if (detail!=null) { heroes=i==2; detailPage=0; Profile(detail); }
            }
            else if (selected.Length==0)
            {
                if (name.StartsWith("act") && actions[i].text=="邀请") WemobaSocial.Invite(ids[i]);
                else Open(tab,page,ids[i]);
            }
        }
    }
}
