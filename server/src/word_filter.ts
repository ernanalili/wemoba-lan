// Bidirectional sensitive-word filter for world chat, room/battle chat, and nicknames.
// Normalizes whitespace, punctuation, zero-width chars, and ASCII case before matching.

const SENSITIVE_TERMS: readonly string[] = [
  // Chinese profanity, insults & vulgar nicknames
  '操你妈', '草你妈', '肏你妈', '日你妈', '干你妈', '操你娘', '草泥马', '操你祖宗', '操全家',
  '操你', '草你', '肏你', '干你娘', '干你妹', '操你妹', '操你爹', '操你爸', '操死', '干死',
  '弄死你', '艹你', '艹死', '妈卖批', '妈卖逼', '马卖批', '妈逼', '马逼', '麻痹', '你妈逼',
  '他妈的', '她妈的', '去你妈', '滚你妈', '死妈', '死全家', '全家死', '死爸', '死爹', '死光',
  '孤儿', '没妈', '没爹', '司马', '你妈', '你爸', '你爹', '你爷', '你祖宗', '叫爸爸', '叫爹',
  '我是你爹', '我是你爸', '乖儿子', '你大爷', '狗东西', '狗娘养', '狗日的', '狗杂种', '狗叫',
  '杂毛', '杂种', '畜生', '野种', '王八蛋', '混蛋', '猪狗', '脑残', '脑瘫', '低能', '弱智',
  '智障', '白痴', '蠢货', '傻叉', '煞笔', '沙逼', '傻逼', '傻比', '傻屄', '憨批', '装逼',
  '逼样', '逼养', '臭逼', '烂逼', '狗逼', '二逼', '二货', '日逼', '操逼', '卖逼', '卖骚',
  '牛逼', '废物', '垃圾玩意', '辣鸡', '吃屎', '去死', '滚蛋', '滚犊子', '滚粗', '我日',
  '我操', '我草', '卧槽', '贱人', '贱货', '婊子', '妓女', '荡妇', '骚货', '骚逼', '骚比',
  '绿茶婊', '鸡巴', '几把', '鸡儿', '蛋疼', '屌丝', '吊毛', '大屌', '奶子', '乳交', '口交',
  '肛交', '自慰', '手淫', '菊花', '淫荡', '淫秽', '淫妇', '猥亵', '强暴', '奸污', '乱搞',
  '色狼', '亀儿子', '龟儿子', '屄', '屌', '艹',
  // Pinyin abbreviations
  'nmsl', 'cnm', 'cnmb', 'tmd', 'nmd', 'mlgb', 'mmp', 'wc', 'wcnm', 'wdnmd', 'rnm', 'qnmd',
  'sb', 'nt', 'fw', 'gzz', 'mb', 'jb', 'jj',
  // English profanity & slurs
  'fuck', 'fuk', 'fck', 'shit', 'bitch', 'bastard', 'asshole', 'dick', 'pussy', 'cunt',
  'whore', 'slut', 'motherfucker', 'nigger', 'nigga', 'faggot', 'retard', 'kys',
  'porn', 'hentai', 'rape', 'sex',
  // Political / illegal / gambling / scam / porn / contact ads
  '习近平', '毛泽东', '邓小平', '江泽民', '胡锦涛', '温家宝', '李克强', '彭丽媛',
  '共产党', '中共', '法轮功', '法轮大法', '李洪志', '六四', '天安门', '八九', '台独',
  '藏独', '疆独', '港独', '反共', '反党', '推翻政府', '达赖', '民运', '维权',
  '色情', '嫖娼', '嫖客', '招嫖', '卖淫', '外围', '包养', '约炮', '约吗', '一夜情',
  '强奸', '轮奸', '乱伦', '裸聊', '裸照', '黄片', '黄网', '黄图', 'av女优', '成人视频',
  '吸毒', '冰毒', '海洛因', '大麻', '可卡因', '摇头丸', '贩毒', '枪支', '弹药', '炸药',
  '博彩', '赌博', '六合彩', '时时彩', '网赌', '澳门赌场', '威尼斯人', '诈骗', '刷单',
  '代练加微信', '卖外挂', '开挂加群', '刷点券', '刷钻石', '免费领皮肤', '加vx', '加v信',
  '加微信', '加微', '加q', '加扣扣', '扣扣', '飞机号', '代充', '卖号', '收号', '租号',
  'vx', 'wx', 'tg', 'qq',
];

const ASCII_WORD_ONLY = new Set([
  'wc', 'jb', 'jj', 'kys', 'fck', 'fuk', 'cnm', 'cnmb', 'tmd', 'nmd', 'nmsl', 'mlgb', 'mmp',
  'wdnmd', 'rnm', 'qnmd', 'sb', 'nt', 'fw', 'gzz', 'mb', 'vx', 'wx', 'tg', 'qq', 'sex',
]);

function foldFullWidthAscii(ch: string): string {
  const code = ch.charCodeAt(0);
  if (code >= 0xff10 && code <= 0xff19) return String.fromCharCode(code - 0xfee0);
  if (code >= 0xff21 && code <= 0xff3a) return String.fromCharCode(code - 0xfee0);
  if (code >= 0xff41 && code <= 0xff5a) return String.fromCharCode(code - 0xfee0);
  return ch;
}

function isIgnorableSeparator(ch: string): boolean {
  const code = ch.charCodeAt(0);
  if (code <= 0x20 || code === 0x7f || code === 0x3000) return true;
  if (code >= 0x200b && code <= 0x200f) return true;
  if (code === 0xfeff) return true;
  return /[\p{P}\p{S}]/u.test(ch);
}

function isAsciiLetterOrDigit(ch: string): boolean {
  const c = foldFullWidthAscii(ch).charCodeAt(0);
  return (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122);
}

interface NormalizedMap {
  norm: string;
  indices: number[];
}

function buildNormalized(chars: string[]): NormalizedMap {
  let norm = '';
  const indices: number[] = [];
  for (let i = 0; i < chars.length; i++) {
    const folded = foldFullWidthAscii(chars[i]);
    if (isIgnorableSeparator(folded)) continue;
    const lower = folded.toLowerCase();
    for (const part of lower) {
      norm += part;
      indices.push(i);
    }
  }
  return { norm, indices };
}

function findMatches(text: string): Array<[number, number]> {
  const chars = Array.from(text);
  const { norm, indices } = buildNormalized(chars);
  if (!norm) return [];
  const ranges: Array<[number, number]> = [];
  for (const rawTerm of SENSITIVE_TERMS) {
    const term = rawTerm.toLowerCase();
    if (!term) continue;
    const isAsciiShort = ASCII_WORD_ONLY.has(term);
    let pos = 0;
    while (pos <= norm.length - term.length) {
      const hit = norm.indexOf(term, pos);
      if (hit < 0) break;
      const end = hit + term.length;
      let boundaryOk = true;
      if (isAsciiShort || /^[a-z0-9]+$/.test(term)) {
        const beforeIdx = indices[hit] - 1;
        const afterIdx = indices[end - 1] + 1;
        if (beforeIdx >= 0 && isAsciiLetterOrDigit(chars[beforeIdx])) boundaryOk = false;
        if (afterIdx < chars.length && isAsciiLetterOrDigit(chars[afterIdx])) boundaryOk = false;
      }
      if (boundaryOk) {
        ranges.push([indices[hit], indices[end - 1]]);
      }
      pos = hit + 1;
    }
  }
  return ranges;
}

export function hasSensitiveWord(text: string): boolean {
  if (!text) return false;
  return findMatches(text).length > 0;
}

export function filterSensitiveText(text: string): string {
  if (!text) return text;
  const matches = findMatches(text);
  if (matches.length === 0) return text;
  const chars = Array.from(text);
  const masked = new Array<boolean>(chars.length).fill(false);
  for (const [start, end] of matches) {
    for (let i = start; i <= end; i++) masked[i] = true;
  }
  let out = '';
  let inMask = false;
  for (let i = 0; i < chars.length; i++) {
    if (masked[i]) {
      if (!inMask) {
        out += '***';
        inMask = true;
      }
    } else {
      inMask = false;
      out += chars[i];
    }
  }
  return out;
}

export function isPlaceholderNickname(name: string): boolean {
  const t = name.trim();
  return !t || t === '离线玩家' || t === '离线' || /^player[-_]?\d*$/i.test(t);
}
