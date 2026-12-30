// Bidirectional sensitive-word filter for world chat, room/battle chat, and nicknames.
// Normalizes whitespace, punctuation, zero-width chars, and ASCII case before matching.

const SENSITIVE_TERMS: readonly string[] = [
  // Chinese profanity & insults
  '操你妈', '草你妈', '肏你妈', '日你妈', '干你妈', '操你娘', '草泥马', '操你祖宗', '操全家',
  '妈逼', '马逼', '麻痹', '你妈逼', '他妈的', '她妈的', '去你妈', '滚你妈', '死妈', '死全家',
  '孤儿', '没妈', '没爹', '司马', 'nmsl', 'cnm', 'tmd', 'nmd', 'mlgb', 'mmp', 'wc', 'wcnm',
  '傻逼', '煞笔', '沙逼', '傻比', '傻屄', '装逼', '逼样', '臭逼', '烂逼', '牛逼', '狗逼',
  '贱人', '贱货', '婊子', '妓女', '荡妇', '骚货', '杂种', '畜生', '野种', '王八蛋', '混蛋',
  '狗日的', '狗娘养', '狗杂种', '狗东西', '猪狗', '脑残', '弱智', '智障', '白痴', '蠢货',
  '废物', '垃圾玩意', '吃屎', '去死', '滚蛋', '滚犊子', '我日', '我操', '我草', '卧槽',
  '鸡巴', 'jb', 'jj', '几把', '屌丝', '吊毛', '龟儿子', '二逼', '二货', '绿茶婊',
  // English profanity & slurs
  'fuck', 'fuk', 'fck', 'shit', 'bitch', 'bastard', 'asshole', 'dick', 'pussy', 'cunt',
  'whore', 'slut', 'motherfucker', 'nigger', 'nigga', 'faggot', 'retard', 'kys',
  // Political / illegal / gambling / scam / porn
  '习近平', '毛泽东', '邓小平', '江泽民', '胡锦涛', '温家宝', '李克强', '彭丽媛',
  '共产党', '中共', '法轮功', '法轮大法', '李洪志', '六四', '天安门', '八九', '台独',
  '藏独', '疆独', '港独', '反共', '反党', '推翻政府', '达赖', '民运', '维权', '色情',
  '嫖娼', '卖淫', '约炮', '一夜情', '强奸', '轮奸', '乱伦', '裸聊', '黄片', 'av女优',
  '吸毒', '冰毒', '海洛因', '大麻', '可卡因', '摇头丸', '贩毒', '枪支', '弹药', '炸药',
  '博彩', '赌博', '六合彩', '时时彩', '网赌', '澳门赌场', '威尼斯人', '代练加微信',
  '卖外挂', '开挂加群', '刷点券', '刷钻石', '免费领皮肤', '加vx', '加v信', '代充',
];

const ASCII_WORD_ONLY = new Set(['wc', 'jb', 'jj', 'kys', 'fck', 'fuk', 'cnm', 'tmd', 'nmd', 'nmsl', 'mlgb', 'mmp']);

function isIgnorableSeparator(ch: string): boolean {
  const code = ch.charCodeAt(0);
  if (code <= 0x20 || code === 0x7f || code === 0x3000) return true;
  if (code >= 0x200b && code <= 0x200f) return true;
  if (code === 0xfeff) return true;
  return /[\p{P}\p{S}]/u.test(ch);
}

function isAsciiLetterOrDigit(ch: string): boolean {
  const c = ch.charCodeAt(0);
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
    const ch = chars[i];
    if (isIgnorableSeparator(ch)) continue;
    const lower = ch.toLowerCase();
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
