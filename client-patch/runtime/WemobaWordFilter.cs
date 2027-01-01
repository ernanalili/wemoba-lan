using System;
using System.Text;

namespace WemobaLan
{
    internal static class WemobaWordFilter
    {
        private static readonly string[] Terms = new string[]
        {
            "操你妈", "草你妈", "肏你妈", "日你妈", "干你妈", "操你娘", "草泥马", "操你祖宗", "操全家",
            "操你", "草你", "肏你", "干你娘", "干你妹", "操你妹", "操你爹", "操你爸", "操死", "干死",
            "弄死你", "艹你", "艹死", "妈卖批", "妈卖逼", "马卖批", "妈逼", "马逼", "麻痹", "你妈逼",
            "他妈的", "她妈的", "去你妈", "滚你妈", "死妈", "死全家", "全家死", "死爸", "死爹", "死光",
            "孤儿", "没妈", "没爹", "司马", "你妈", "你爸", "你爹", "你爷", "你祖宗", "叫爸爸", "叫爹",
            "我是你爹", "我是你爸", "乖儿子", "你大爷", "狗东西", "狗娘养", "狗日的", "狗杂种", "狗叫",
            "杂毛", "杂种", "畜生", "野种", "王八蛋", "混蛋", "猪狗", "脑残", "脑瘫", "低能", "弱智",
            "智障", "白痴", "蠢货", "傻叉", "煞笔", "沙逼", "傻逼", "傻比", "傻屄", "憨批", "装逼",
            "逼样", "逼养", "臭逼", "烂逼", "狗逼", "二逼", "二货", "日逼", "操逼", "卖逼", "卖骚",
            "牛逼", "废物", "垃圾玩意", "辣鸡", "吃屎", "去死", "滚蛋", "滚犊子", "滚粗", "我日",
            "我操", "我草", "卧槽", "贱人", "贱货", "婊子", "妓女", "荡妇", "骚货", "骚逼", "骚比",
            "绿茶婊", "鸡巴", "几把", "鸡儿", "蛋疼", "屌丝", "吊毛", "大屌", "奶子", "乳交", "口交",
            "肛交", "自慰", "手淫", "菊花", "淫荡", "淫秽", "淫妇", "猥亵", "强暴", "奸污", "乱搞",
            "色狼", "亀儿子", "龟儿子", "屄", "屌", "艹",
            "nmsl", "cnm", "cnmb", "tmd", "nmd", "mlgb", "mmp", "wc", "wcnm", "wdnmd", "rnm", "qnmd",
            "sb", "nt", "fw", "gzz", "mb", "jb", "jj",
            "fuck", "fuk", "fck", "shit", "bitch", "bastard", "asshole", "dick", "pussy", "cunt",
            "whore", "slut", "motherfucker", "nigger", "nigga", "faggot", "retard", "kys",
            "porn", "hentai", "rape", "sex",
            "习近平", "毛泽东", "邓小平", "江泽民", "胡锦涛", "温家宝", "李克强", "彭丽媛",
            "共产党", "中共", "法轮功", "法轮大法", "李洪志", "六四", "天安门", "八九", "台独",
            "藏独", "疆独", "港独", "反共", "反党", "推翻政府", "达赖", "民运", "维权",
            "色情", "嫖娼", "嫖客", "招嫖", "卖淫", "外围", "包养", "约炮", "约吗", "一夜情",
            "强奸", "轮奸", "乱伦", "裸聊", "裸照", "黄片", "黄网", "黄图", "av女优", "成人视频",
            "吸毒", "冰毒", "海洛因", "大麻", "可卡因", "摇头丸", "贩毒", "枪支", "弹药", "炸药",
            "博彩", "赌博", "六合彩", "时时彩", "网赌", "澳门赌场", "威尼斯人", "诈骗", "刷单",
            "代练加微信", "卖外挂", "开挂加群", "刷点券", "刷钻石", "免费领皮肤", "加vx", "加v信",
            "加微信", "加微", "加q", "加扣扣", "扣扣", "飞机号", "代充", "卖号", "收号", "租号",
            "vx", "wx", "tg", "qq"
        };

        internal static bool IsPlaceholderNickname(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;
            string t = text.Trim();
            if (t.Length == 0 || t == "离线玩家" || t == "离线") return true;
            return false;
        }

        private static char FoldFullWidthAscii(char c)
        {
            if (c >= '\uff10' && c <= '\uff19') return (char)(c - 0xfee0);
            if (c >= '\uff21' && c <= '\uff3a') return (char)(c - 0xfee0);
            if (c >= '\uff41' && c <= '\uff5a') return (char)(c - 0xfee0);
            return c;
        }

        private static bool IsIgnorable(char c)
        {
            c = FoldFullWidthAscii(c);
            if (c <= ' ' || c == 0x7f || c == '\u3000') return true;
            if (c >= '\u200b' && c <= '\u200f') return true;
            if (c == '\ufeff') return true;
            if (c < 128) return !IsAsciiAlnum(c);
            if ((c >= '\u2000' && c <= '\u206f') || (c >= '\u3001' && c <= '\u303f') ||
                (c >= '\uff00' && c <= '\uff0f') || (c >= '\uff1a' && c <= '\uff20') ||
                (c >= '\uff3b' && c <= '\uff40') || (c >= '\uff5b' && c <= '\uff65'))
                return true;
            return false;
        }

        private static bool IsAsciiAlnum(char c)
        {
            c = FoldFullWidthAscii(c);
            return (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
        }

        private static bool IsPureAsciiAlnum(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (!IsAsciiAlnum(s[i])) return false;
            return s.Length > 0;
        }

        private static bool[] MarkMatches(string text, out bool any)
        {
            any = false;
            if (string.IsNullOrEmpty(text)) return null;
            int n = text.Length;
            char[] normChars = new char[n];
            int[] idxMap = new int[n];
            int normLen = 0;
            for (int i = 0; i < n; i++)
            {
                char c = FoldFullWidthAscii(text[i]);
                if (IsIgnorable(c)) continue;
                normChars[normLen] = (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c;
                idxMap[normLen] = i;
                normLen++;
            }
            if (normLen == 0) return null;
            string norm = new string(normChars, 0, normLen);
            bool[] masked = null;
            for (int t = 0; t < Terms.Length; t++)
            {
                string term = Terms[t];
                int tLen = term.Length;
                if (tLen == 0 || tLen > normLen) continue;
                bool asciiWord = IsPureAsciiAlnum(term);
                int pos = 0;
                while (pos <= normLen - tLen)
                {
                    int hit = norm.IndexOf(term, pos, StringComparison.Ordinal);
                    if (hit < 0) break;
                    int origStart = idxMap[hit];
                    int origEnd = idxMap[hit + tLen - 1];
                    bool ok = true;
                    if (asciiWord)
                    {
                        if (origStart > 0 && IsAsciiAlnum(text[origStart - 1])) ok = false;
                        if (origEnd + 1 < n && IsAsciiAlnum(text[origEnd + 1])) ok = false;
                    }
                    if (ok)
                    {
                        if (masked == null) masked = new bool[n];
                        for (int k = origStart; k <= origEnd; k++) masked[k] = true;
                        any = true;
                    }
                    pos = hit + 1;
                }
            }
            return masked;
        }

        internal static bool ContainsSensitive(string text)
        {
            bool any;
            MarkMatches(text, out any);
            return any;
        }

        internal static string Mask(string text)
        {
            bool any;
            bool[] masked = MarkMatches(text, out any);
            if (!any || masked == null) return text;
            StringBuilder sb = new StringBuilder(text.Length);
            bool inMask = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (masked[i])
                {
                    if (!inMask) { sb.Append("***"); inMask = true; }
                }
                else
                {
                    inMask = false;
                    sb.Append(text[i]);
                }
            }
            return sb.ToString();
        }
    }
}
