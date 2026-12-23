using System;
using UnityEngine;

namespace WemobaLan
{
    /// <summary>
    /// 《全民超神》首页官方冬季/春节冰雪主题背景解析器（零 OnGUI、零自绘悬浮按钮）。
    /// 默认优先锁定最具冰雪节日氛围的官方「极光女神 · 菲欧娜」（UI_BG_jgns）动态冰雪主场景，
    /// 与 V54 官方底栏红福/积雪/冰棱（festivalObj）、排行抽屉积雪、全屏飘雪特效（effectObjs）及节日 BGM 浑然一体；
    /// 若 PlayerPrefs["wemoba_home_bg_rotate"] == 1，则仍支持按 10 张官方原版动态英雄背景冷启动轮播。
    /// </summary>
    public static class WemobaHomeBgSwitcher
    {
        public const string PrefsIdxKey = "wemoba_home_bg_idx";
        public const string PrefsRotateKey = "wemoba_home_bg_rotate";
        public const string FestivalWinterHeroBg = "UI_BG_jgns";

        private static readonly string[] OfficialHeroBgs = new string[]
        {
            "UI_BG_jgns", // 1. 极光女神 · 菲欧娜（官方冬季冰雪极光主题）
            "UI_BG_ydn",  // 2. 智慧女神 · 雅典娜
            "UI_BG_szs",  // 3. 圣战神 · 凯文
            "UI_BG_jlns", // 4. 精灵女神 · 狄安娜（官服隐藏原版）
            "UI_BG_aywz", // 5. 暗影舞者 · 天舞
            "UI_BG_lfe",  // 6. 风暴天使 · 拉斐尔（官服隐藏原版）
            "UI_BG_xsm",  // 7. 超神小师妹 · 菲莉
            "UI_BG_zltj", // 8. 功夫之神 · 阿宝
            "UI_BG_djzs", // 9. 地精之神 · 皮奇（官服隐藏原版）
            "UI_BG_srzs"  // 10. 兽人之神 · 欧克
        };

        private static bool _resolvedThisLaunch = false;
        private static string _sessionBgKey = null;

        public static bool IsValidOfficialBgKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }
            for (int i = 0; i < OfficialHeroBgs.Length; i++)
            {
                if (OfficialHeroBgs[i] == key)
                {
                    return true;
                }
            }
            return false;
        }

        public static string ResolveSavedBgKey(string fallbackKey)
        {
            string safeFallback = IsValidOfficialBgKey(fallbackKey) ? fallbackKey : FestivalWinterHeroBg;
            try
            {
                if (_resolvedThisLaunch && IsValidOfficialBgKey(_sessionBgKey))
                {
                    MainEntryCtrl.activityPrefabPath = _sessionBgKey;
                    return _sessionBgKey;
                }

                string chosen = safeFallback;
                if (PlayerPrefs.GetInt(PrefsRotateKey, 0) == 1)
                {
                    int len = OfficialHeroBgs.Length;
                    int idx = PlayerPrefs.GetInt(PrefsIdxKey, 0);
                    idx = ((idx % len) + len) % len;
                    chosen = OfficialHeroBgs[idx];
                    PlayerPrefs.SetInt(PrefsIdxKey, (idx + 1) % len);
                    PlayerPrefs.Save();
                }

                if (!IsValidOfficialBgKey(chosen))
                {
                    chosen = FestivalWinterHeroBg;
                }

                _resolvedThisLaunch = true;
                _sessionBgKey = chosen;
                MainEntryCtrl.activityPrefabPath = chosen;
                return chosen;
            }
            catch
            {
                _resolvedThisLaunch = true;
                _sessionBgKey = safeFallback;
                try
                {
                    MainEntryCtrl.activityPrefabPath = safeFallback;
                }
                catch
                {
                }
                return safeFallback;
            }
        }
    }
}
