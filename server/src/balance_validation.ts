import { readFileSync } from 'node:fs';

// Both src/ and dist/src/ resolve the same immutable asset.
const root = import.meta.url.endsWith('.ts') ? '../' : '../../';
type Row = Record<string, any>;
export const catalog: {
  heroes: Row[], skills: Record<number, Row>, tips: Record<number, Row>,
  icons: string[], vroles: Row[],
  arms: Row[], shops: Row[], buffs: Record<number, Row>, groups: Record<number, Row[]>, occupied: number[]
} = JSON.parse(readFileSync(new URL(root + 'assets/balance_base_catalog.json', import.meta.url), 'utf8'));
export type Patch = Partial<Record<'arms'|'skills'|'shops'|'buffs', Row[]>>;
export const armStats = Object.keys(catalog.arms[0]).filter(k => k.startsWith('dw') && !['dwID','dwSkillVirtualRoleID'].includes(k));
const originals = new Map(catalog.arms.map(a => [a.dwID, a]));
const integer = (v: unknown, min = 0, max = 10000000): v is number =>
  typeof v === 'number' && Number.isInteger(v) && v >= min && v <= max;
const string = (v: unknown, size: number) => typeof v === 'string' && !v.includes('\0') &&
  Buffer.byteLength(v) < size && Buffer.from(v).toString() === v;
const object = (v: unknown): v is Row => !!v && typeof v === 'object' && !Array.isArray(v);

export function validateBalancePatch(input: unknown) {
  const checks = ['主键与数值范围','外键与索引','合成树无环','合成差价','商店网格','唯一被动互斥'].map(name =>
    ({ name, errors: [] as string[], warnings: [] as string[] }));
  const result = () => ({ valid: checks.every(c => !c.errors.length), checks });
  function error(i: number, msg: string) {
    if (checks[i].errors.length < 30) checks[i].errors.push(msg);
  }
  function fields(row: Row, names: string[], label: string) {
    for (const k of Object.keys(row)) if (!names.includes(k)) error(0, label + ' 未知字段 ' + k);
  }
  function rows(v: unknown, key: string, label: string, max = 2147483647) {
    const seen = new Set<string>();
    if (v === undefined) return [];
    if (!Array.isArray(v)) { error(0,label + ' 应为数组'); return []; }
    return v.filter((r): r is Row => {
      if (!object(r) || !integer(r[key], key === 'index' ? 0 : 1, max)) {
        error(0,label + ' 无效 ' + key); return false;
      }
      if (key === 'wArmID' && !integer(r.iMapID)) { error(1,'地图 ID 无效'); return false; }
      const id = key === 'wArmID' ? r.iMapID + '/' + r[key] : String(r[key]);
      if (seen.has(id)) { error(0,label + ' 重复 ' + id); return false; }
      seen.add(id);
      return true;
    });
  }
  if (!object(input)) { error(0,'补丁应为对象'); return result(); }
  fields(input,['arms','skills','shops','buffs'],'补丁');
  const buffIds = new Set(Object.keys(catalog.buffs).map(Number));
  for (const b of rows(input.buffs,'iId','Buff')) {
    const params = ['iTriggerIntParams1','iTriggerIntParams2','iTriggerIntParams3'];
    fields(b,['iId','clone_from','iBuffTime',...params],'Buff ' + b.iId);
    if (catalog.buffs[b.iId] ? 'clone_from' in b : !integer(b.clone_from,1,2147483647) || !catalog.buffs[b.clone_from])
      error(1,'Buff ' + b.iId + ' 须使用有效原版模板，且不能覆盖已有 ID');
    if ('iBuffTime' in b && !integer(b.iBuffTime)) error(0,'Buff 时长越界');
    for (const k of params) if (k in b && !integer(b[k],-10000000)) error(0,'Buff 参数越界');
    buffIds.add(b.iId);
  }
  for (const s of rows(input.skills,'iId','技能')) {
    const src = catalog.skills[s.iId], tag = '技能 ' + s.iId;
    if (!src) { error(1,tag + ' 不存在'); continue; }
    const stats = ['iCoolDown','iCoolDownExt','iDist','iConsume'];
    fields(s,['iId','phases','szSkillTips',...stats],tag);
    for (const k of stats) if (k in s && !integer(s[k])) error(0,tag + ' ' + k);
    if ('szSkillTips' in s && (!catalog.tips[s.iId] || !string(s.szSkillTips,1024))) error(1,tag + ' 文案不存在或过长');
    for (const p of rows(s.phases,'index',tag)) {
      fields(p,['index','iAttackPercent_D4','iRange','effects'],tag);
      const base = src.phases[p.index];
      if (!base) { error(1,tag + ' Phase 越界'); continue; }
      for (const k of ['iAttackPercent_D4','iRange']) if (k in p && !integer(p[k])) error(0,tag + ' ' + k);
      for (const e of rows(p.effects,'index',tag)) {
        const coes = ['iPhyCoe','iMagicCoe','iSkillCoe'];
        fields(e,['index','param',...coes],tag);
        const effect = base.effects[e.index];
        if (!effect) { error(1,tag + ' Effect 越界'); continue; }
        for (const k of coes) if (k in e && !integer(e[k],-10000000)) error(0,tag + ' ' + k);
        if ('param' in e && (!Array.isArray(e.param) || e.param.length !== effect.param.length ||
            e.param.some((n: unknown) => !integer(n,-2147483648,2147483647)))) error(0,tag + ' param 无效');
        else if (effect.bEffecType === 4 && e.param && !buffIds.has(e.param[0])) error(1,tag + ' Buff 无效');
      }
    }
  }
  const arms = new Map(originals);
  const edits = rows(input.arms,'dwID','装备',65535);
  for (const a of edits) {
    const id = a.dwID, src = originals.get(id), tag = '装备 ' + id;
    fields(a,['dwID','szDescription','ComposePartList','astBuffList','iQuality',...armStats,
      'szName','szIcon','dwSkillVirtualRoleID','stSkillInfo',...src ? [] : ['bArmType','icon_template_arm_id']],tag);
    if ((!src || 'szName' in a) && (!string(a.szName,32) || !a.szName.trim())) error(0,tag + ' 名称无效');
    if ('szIcon' in a && !catalog.icons.includes(a.szIcon)) error(1,tag + ' 图标不存在');
    if ('dwSkillVirtualRoleID' in a || 'stSkillInfo' in a) {
      const role = a.dwSkillVirtualRoleID, info = a.stSkillInfo;
      if (role !== 0 && !catalog.vroles.some(v => v.dwSkillVirtualRoleID === role))
        error(1,tag + ' 虚拟技能模板无效');
      if (!object(info)) error(0,tag + ' 虚拟技能与 stSkillInfo 须同时提供');
      else {
        fields(info,['iID','iPriority'],tag + ' stSkillInfo');
        if (!integer(info.iID,0,65535) || !integer(info.iPriority,0,65535) ||
            (role === 0 && (info.iID !== 0 || info.iPriority !== 0)))
          error(0,tag + ' 技能组或优先级无效，清除技能时两者须为 0');
      }
    }
    if (!src) {
      if (!(integer(id,9000,9999) || integer(id,50000,59999)) || catalog.occupied.includes(id)) error(0,tag + ' ID 不可用');
      if (!integer(a.bArmType,1,5) || !integer(a.dwPrice) ||
          !integer(a.iQuality,0,3)) error(0,tag + ' 分类、价格或品质无效');
      if (('icon_template_arm_id' in a || !('szIcon' in a)) && !originals.has(a.icon_template_arm_id)) error(1,tag + ' 图标模板无效');
    }
    if ('iQuality' in a && !integer(a.iQuality,0,3)) error(0,tag + ' 品质无效');
    if ('szDescription' in a && !string(a.szDescription,512)) error(0,tag + ' 描述过长');
    for (const k of armStats) if (k in a && !integer(a[k])) error(0,tag + ' ' + k);
    if ('ComposePartList' in a && (!Array.isArray(a.ComposePartList) || a.ComposePartList.length > 3 ||
        a.ComposePartList.some((n: unknown) => !integer(n,1,65535)))) { error(1,tag + ' 散件无效'); continue; }
    if ('astBuffList' in a) {
      if (!Array.isArray(a.astBuffList) || a.astBuffList.length > 3 || !a.astBuffList.every(object)) {
        error(1,tag + ' 被动列表无效'); continue;
      }
      for (const b of a.astBuffList) {
        fields(b,['iID','iPriority','iBuffID','szDesc'],tag);
        if (!(integer(b.iID,1,80) || integer(b.iID,101,65535)) || !integer(b.iPriority,0,65535) ||
            !string(b.szDesc,512)) error(0,tag + ' 被动组、优先级或描述无效');
        if (!buffIds.has(b.iBuffID) && !(b.iBuffID === 0 && src?.astBuffList.some((v: Row) =>
            v.iID === b.iID && !v.iBuffID))) error(1,tag + ' Buff 不存在');
      }
    }
    if ((!src && (!integer(a.bArmType,1,5) || !string(a.szName,32))) ||
        ('dwPrice' in a && !integer(a.dwPrice)) || a.astBuffList?.some((b: Row) =>
          !integer(b.iID) || !integer(b.iPriority))) continue;
    arms.set(id,{ ComposePartList: [], astBuffList: [], ...src, ...a });
  }
  const incoming = new Map<number, number>(), parents = new Map<number, number[]>();
  const queue: number[] = [];
  for (const [id,a] of arms) {
    let cost = 0, count = 0;
    for (const part of a.ComposePartList) {
      if (!arms.has(part)) { error(1,id + ' 未知散件 ' + part); continue; }
      cost += arms.get(part)!.dwPrice;
      count++;
      if (!parents.has(part)) parents.set(part,[]);
      parents.get(part)!.push(id);
    }
    if (cost > a.dwPrice) error(3,id + ' 差价 ' + (a.dwPrice - cost));
    incoming.set(id,count);
    if (!count) queue.push(id);
  }
  for (const id of queue) for (const parent of parents.get(id) ?? []) {
    const n = incoming.get(parent)! - 1;
    incoming.set(parent,n);
    if (!n) queue.push(parent);
  }
  if (queue.length !== arms.size) error(2,'合成循环涉及 ' + [...incoming].filter(([,n]) => n).map(([id]) => id).join(','));
  const shops = new Map(catalog.shops.map(s => [s.iMapID + '/' + s.wArmID,s]));
  for (const s of rows(input.shops,'wArmID','商店',65535)) {
    fields(s,['iMapID','wArmID','bListID_X','bListID_Y'],'商店');
    if (![1,1902,1908].includes(s.iMapID) || !arms.has(s.wArmID)) error(1,'地图或装备不存在');
    if (!integer(s.bListID_X,1,3) || !integer(s.bListID_Y,1,15)) { error(4,'商店坐标越界'); continue; }
    shops.set(s.iMapID + '/' + s.wArmID,s);
  }
  const cells = new Map<string,number>();
  for (const s of shops.values()) {
    const cell = [s.iMapID,arms.get(s.wArmID)?.bArmType,s.bListID_X,s.bListID_Y].join('/');
    if (!integer(s.bListID_X,1,3) || !integer(s.bListID_Y,1,15)) error(4,cell + ' 越界');
    if (cells.has(cell)) error(4,cell + ' 冲突 ' + cells.get(cell) + ' 与 ' + s.wArmID);
    cells.set(cell,s.wArmID);
  }
  for (const a of edits) if (a.astBuffList && arms.get(a.dwID)?.astBuffList === a.astBuffList) {
    for (const b of a.astBuffList) for (const other of arms.values()) {
      if (other.dwID === a.dwID || !b.iBuffID) continue;
      for (const v of other.astBuffList) if (v.iID === b.iID && checks[5].warnings.length < 100)
        checks[5].warnings.push('组 ' + b.iID + ' · ' + a.dwID + '(' + b.iPriority + ') 与 ' + other.szName +
          '(' + v.iPriority + ') 互斥，' + (v.iPriority === b.iPriority ? '先装备者生效' : v.iPriority > b.iPriority ? '对方优先' : '本件优先'));
    }
  }
  return result();
}
