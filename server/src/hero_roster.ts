/**
 * Verified Playable Hero & Physical Skin Roster extracted read-only from:
 *   - wemoba-lan/ref-assets-dump/tables/HeroDesc.json (all 73 heroes with bHeroState == 0)
 *   - wemoba-lan/ref-assets-dump/tables/HeroSkinDesc.json
 *   - wemoba-lan/client-patch/out/wemoba-lan-dev-hotfix-v8.1-signed.apk (assets/Res/H_R_<hero>_<skin>.bytes)
 *
 * Exact verified totals:
 *   - 73 playable heroes (bHeroState == 0)
 *   - 183 selectable skins (73 default skins + 110 non-default skins)
 *   - 10391 (#39 风暴天使) uses the default 1039 portraits
 *   - Excluded 3 unshipped skins missing physical H_R_<hero>_<skin>.bytes:
 *     1101 (#36 睡眠之神), 10283 (#28 精灵女神), 10521 (#52 血刀酋长)
 */
export interface VerifiedBotHeroEntry {
  readonly heroId: number;
  readonly name: string;
  readonly defaultSkinId: number;
  readonly nonDefaultSkins: readonly number[];
}

export const REAL_BOT_HERO_ROSTER: readonly VerifiedBotHeroEntry[] = [
  { heroId: 22, name: '极光女神', defaultSkinId: 1022, nonDefaultSkins: [10221, 10222] },
  { heroId: 23, name: '玉面剑魔', defaultSkinId: 1023, nonDefaultSkins: [10231, 10232, 10233, 10234] },
  { heroId: 27, name: '地精之神', defaultSkinId: 1027, nonDefaultSkins: [] },
  { heroId: 28, name: '精灵女神', defaultSkinId: 1028, nonDefaultSkins: [10281, 10282] },
  { heroId: 29, name: '冥王', defaultSkinId: 1029, nonDefaultSkins: [10291, 10292] },
  { heroId: 30, name: '沙漠死神', defaultSkinId: 1030, nonDefaultSkins: [10301] },
  { heroId: 33, name: '暗影舞者', defaultSkinId: 1033, nonDefaultSkins: [10331, 10332] },
  { heroId: 34, name: '兽人之神', defaultSkinId: 1034, nonDefaultSkins: [10341, 10342, 10343] },
  { heroId: 35, name: '狂暴泰坦', defaultSkinId: 1035, nonDefaultSkins: [10351, 10352] },
  { heroId: 36, name: '睡眠之神', defaultSkinId: 1036, nonDefaultSkins: [10361, 10362, 10363] },
  { heroId: 37, name: '众神之王', defaultSkinId: 1037, nonDefaultSkins: [10371, 10372, 10373] },
  { heroId: 38, name: '斗战神', defaultSkinId: 1038, nonDefaultSkins: [10381, 10382] },
  { heroId: 39, name: '风暴天使', defaultSkinId: 1039, nonDefaultSkins: [10391, 10392, 10393] },
  { heroId: 40, name: '功夫之神', defaultSkinId: 1040, nonDefaultSkins: [10401] },
  { heroId: 41, name: '圣战神', defaultSkinId: 1041, nonDefaultSkins: [10411, 10412, 10413, 10414] },
  { heroId: 42, name: '小爱神', defaultSkinId: 1042, nonDefaultSkins: [10421] },
  { heroId: 43, name: '水之天使', defaultSkinId: 1043, nonDefaultSkins: [10431] },
  { heroId: 44, name: '邪火神', defaultSkinId: 1044, nonDefaultSkins: [10441, 10442, 10444, 10445] },
  { heroId: 45, name: '黑魔法之神', defaultSkinId: 1045, nonDefaultSkins: [10451, 10452] },
  { heroId: 46, name: '牛头人之神', defaultSkinId: 1046, nonDefaultSkins: [10461, 10462, 10463] },
  { heroId: 47, name: '矮人之神', defaultSkinId: 1047, nonDefaultSkins: [10471, 10472] },
  { heroId: 48, name: '双子座星皇', defaultSkinId: 1048, nonDefaultSkins: [10481] },
  { heroId: 49, name: '处女座星皇', defaultSkinId: 1049, nonDefaultSkins: [10491, 10492] },
  { heroId: 50, name: '精灵王子', defaultSkinId: 1050, nonDefaultSkins: [10501, 10502, 10503, 10504] },
  { heroId: 51, name: '智慧女神', defaultSkinId: 1051, nonDefaultSkins: [10511, 10512] },
  { heroId: 52, name: '血刀酋长', defaultSkinId: 1052, nonDefaultSkins: [10522] },
  { heroId: 53, name: '偷心魅魔', defaultSkinId: 1053, nonDefaultSkins: [10531, 10532, 10533, 10534] },
  { heroId: 54, name: '灵狐公主', defaultSkinId: 1054, nonDefaultSkins: [10541, 10542] },
  { heroId: 55, name: '海鲨之王', defaultSkinId: 1055, nonDefaultSkins: [10551] },
  { heroId: 56, name: '堕落天使', defaultSkinId: 1056, nonDefaultSkins: [10561, 10562, 10563, 10564] },
  { heroId: 57, name: '科技之神', defaultSkinId: 1057, nonDefaultSkins: [10571, 10572] },
  { heroId: 58, name: '太阳神', defaultSkinId: 1058, nonDefaultSkins: [10581, 10583] },
  { heroId: 59, name: '海皇', defaultSkinId: 1059, nonDefaultSkins: [] },
  { heroId: 60, name: '七海之王', defaultSkinId: 1060, nonDefaultSkins: [10601, 10602, 10603] },
  { heroId: 61, name: '超神小师妹', defaultSkinId: 1061, nonDefaultSkins: [10611, 10612] },
  { heroId: 62, name: '斯巴达之王', defaultSkinId: 1062, nonDefaultSkins: [10621, 10622, 10623] },
  { heroId: 63, name: '光芒狮王', defaultSkinId: 1063, nonDefaultSkins: [10631] },
  { heroId: 64, name: '机械姬', defaultSkinId: 1064, nonDefaultSkins: [10641] },
  { heroId: 65, name: '蛇发魔女', defaultSkinId: 1065, nonDefaultSkins: [10651] },
  { heroId: 66, name: '光速小子', defaultSkinId: 1066, nonDefaultSkins: [10661, 10662] },
  { heroId: 67, name: '无双飞将', defaultSkinId: 1067, nonDefaultSkins: [10671, 10672] },
  { heroId: 68, name: '寒冬之心', defaultSkinId: 1068, nonDefaultSkins: [10681] },
  { heroId: 69, name: '圣剑女皇', defaultSkinId: 1069, nonDefaultSkins: [10691, 10692] },
  { heroId: 70, name: '月琴仙', defaultSkinId: 1070, nonDefaultSkins: [] },
  { heroId: 71, name: '暴力天女', defaultSkinId: 1071, nonDefaultSkins: [10711, 10712] },
  { heroId: 72, name: '雷神之锤', defaultSkinId: 1072, nonDefaultSkins: [10722] },
  { heroId: 73, name: '预言女王', defaultSkinId: 1073, nonDefaultSkins: [] },
  { heroId: 74, name: '炼金皇后', defaultSkinId: 1074, nonDefaultSkins: [10742, 10743] },
  { heroId: 75, name: '厄运之森', defaultSkinId: 1075, nonDefaultSkins: [10751] },
  { heroId: 76, name: '精武掌门', defaultSkinId: 1076, nonDefaultSkins: [10761, 10762] },
  { heroId: 77, name: '圣光女神', defaultSkinId: 1077, nonDefaultSkins: [10771] },
  { heroId: 78, name: '维京龙骑', defaultSkinId: 1078, nonDefaultSkins: [10781] },
  { heroId: 79, name: '鹰锋之忍', defaultSkinId: 1079, nonDefaultSkins: [10791, 10792] },
  { heroId: 80, name: '爆破萝莉', defaultSkinId: 1080, nonDefaultSkins: [10801] },
  { heroId: 81, name: '电磁机皇', defaultSkinId: 1081, nonDefaultSkins: [10811] },
  { heroId: 82, name: '永夜灯神', defaultSkinId: 1082, nonDefaultSkins: [] },
  { heroId: 83, name: '恶魔之吻', defaultSkinId: 1083, nonDefaultSkins: [10831] },
  { heroId: 84, name: '圣殿骑士', defaultSkinId: 1084, nonDefaultSkins: [] },
  { heroId: 85, name: '虎威将军', defaultSkinId: 1085, nonDefaultSkins: [10851, 10852] },
  { heroId: 86, name: '核金弹头', defaultSkinId: 1086, nonDefaultSkins: [10861] },
  { heroId: 87, name: '猩红之影', defaultSkinId: 1087, nonDefaultSkins: [10871] },
  { heroId: 88, name: '天猿首领', defaultSkinId: 1088, nonDefaultSkins: [10881] },
  { heroId: 89, name: '兽灵守护', defaultSkinId: 1089, nonDefaultSkins: [] },
  { heroId: 90, name: '吞神童子', defaultSkinId: 1090, nonDefaultSkins: [] },
  { heroId: 91, name: '野性之力', defaultSkinId: 1091, nonDefaultSkins: [] },
  { heroId: 92, name: '巨蟹座星皇', defaultSkinId: 1092, nonDefaultSkins: [] },
  { heroId: 93, name: '次元突破', defaultSkinId: 1093, nonDefaultSkins: [] },
  { heroId: 94, name: '瘟疫术士', defaultSkinId: 1094, nonDefaultSkins: [] },
  { heroId: 95, name: '霜狼酋长', defaultSkinId: 1095, nonDefaultSkins: [] },
  { heroId: 96, name: '神隐之界', defaultSkinId: 1096, nonDefaultSkins: [] },
  { heroId: 97, name: '刀锋少女', defaultSkinId: 1097, nonDefaultSkins: [] },
  { heroId: 98, name: '小丑傀儡师', defaultSkinId: 1098, nonDefaultSkins: [] },
  { heroId: 102, name: '机械哥布林', defaultSkinId: 1102, nonDefaultSkins: [] },
];

export const REAL_BOT_HERO_BY_ID: ReadonlyMap<number, VerifiedBotHeroEntry> =
  new Map(REAL_BOT_HERO_ROSTER.map((entry) => [entry.heroId, entry]));
