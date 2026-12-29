import { normalizeAccount } from './account_store.ts';
import { createHash } from 'node:crypto';
import { existsSync, linkSync, mkdirSync, readFileSync, readdirSync, renameSync, unlinkSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { armStats, catalog, validateBalancePatch, type Patch } from './balance_validation.ts';
export { validateBalancePatch };

export function canonical(value: unknown): string {
  if (Array.isArray(value)) return '[' + value.map(canonical).join(',') + ']';
  if (value && typeof value === 'object') return '{' + Object.entries(value)
    .sort(([a],[b]) => a < b ? -1 : a > b ? 1 : 0)
    .map(([key,v]) => JSON.stringify(key) + ':' + canonical(v)).join(',') + '}';
  return JSON.stringify(value);
}
function digest(patch: Patch) {
  return Object.keys(patch).length ? createHash('sha256').update(canonical(patch)).digest('hex') : '';
}
interface Release {
  rev: number; ts: number; patch: Patch; sha256: string; canary_accounts: string[]; changelog: string;
}
const vanilla: Release = { rev:0, ts:0, patch:{}, sha256:'', canary_accounts:[], changelog:'' };
export class BalanceError extends Error {}

// Discard identity-only rows and explicit resets so a vanilla draft never changes data_hash.
function differs(row: Record<string, any>, base: Record<string, any>): boolean {
  return Object.entries(row).some(([key,value]) => {
    if (key === 'index') return false;
    if (key === 'phases' || key === 'effects') return value.some((part: Record<string, any>) =>
      differs(part,base[key][part.index]));
    if (key === 'stSkillInfo') return differs(value,base[key]);
    return canonical(value) !== canonical(base[key]);
  });
}

function checked(input: unknown): Patch {
  const { valid, checks } = validateBalancePatch(input);
  if (!valid) throw new BalanceError(checks.flatMap(c => c.errors).join(' / '));
  const patch: Patch = {};
  for (const key of ['skills','arms','shops','buffs'] as const) {
    const list = (input as Patch)[key]?.filter(r => {
      switch (key) {
        case 'skills': return differs(r,{ ...catalog.skills[r.iId], ...catalog.tips[r.iId] });
        case 'arms': {
          const original = catalog.arms.find(a => a.dwID === r.dwID);
          return !original || differs(r,original);
        }
        case 'shops': return differs(r,catalog.shops.find(s => s.iMapID === r.iMapID && s.wArmID === r.wArmID) ?? {});
        case 'buffs': return differs(r,{ iId:r.iId, ...catalog.buffs[r.iId] });
      }
    });
    if (list?.length) patch[key] = list;
  }
  return patch;
}

export class BalanceStore {
  private readonly dir: string;
  private readonly history = new Map<number,string>();
  private readonly summaries = new Map<number,Omit<Release,'patch'>>();
  private draft: Patch;
  private published: Release;
  private canary: Release;
  private next = 1;

  constructor(accountDataDir: string) {
    this.dir = path.join(accountDataDir,'balance');
    this.scanHistory();
    this.published = this.read('published.json');
    this.canary = this.read('canary.json');
    this.next = Math.max(this.next,this.published.rev + 1,this.canary.rev + 1);
    this.draft = existsSync(path.join(this.dir,'draft.json')) ?
      checked(JSON.parse(readFileSync(path.join(this.dir,'draft.json'),'utf8'))) : this.published.patch;
  }

  private scanHistory() {
    const releases = path.join(this.dir,'releases');
    if (existsSync(releases)) for (const name of readdirSync(releases).sort()) {
      const match = /^rev_(\d+)_\d+\.json$/.exec(name);
      if (!match) continue;
      const rev = Number(match[1]);
      const file = path.join('releases',name);
      if (this.history.has(rev) && this.history.get(rev) !== file) throw new Error('Duplicate balance rev ' + rev);
      this.history.set(rev,file);
      this.next = Math.max(this.next,rev + 1);
    }
  }

  private read(file: string): Release {
    const name = path.join(this.dir,file);
    if (!existsSync(name) && !file.startsWith('releases/')) return vanilla;
    const r: Release = JSON.parse(readFileSync(name,'utf8'));
    if (digest(checked(r.patch)) !== r.sha256) throw new Error('Balance digest mismatch ' + file);
    return r;
  }

  private write(file: string, value: unknown) {
    const name = path.join(this.dir,file);
    mkdirSync(path.dirname(name),{recursive:true});
    writeFileSync(name + '.tmp',canonical(value));
    if (file.startsWith('releases/')) {
      linkSync(name + '.tmp',name); // no overwrite, even on a conflicting revision
      unlinkSync(name + '.tmp');
    } else renameSync(name + '.tmp',name);
  }

  getState() {
    const history = [...this.history.keys()].sort((a,b) => b-a).map(rev => {
      const cached = this.summaries.get(rev);
      if (cached) return cached;
      const { patch, ...info } = this.read(this.history.get(rev)!);
      this.summaries.set(rev,info);
      return info;
    });
    return { draft:this.draft, published:this.published, canary:this.canary.rev > this.published.rev ? this.canary : null,
      history, ...validateBalancePatch(this.draft) };
  }

  getCatalogSummary() {
    const { skills, tips, ...summary } = catalog;
    return { ...summary, armStats };
  }

  getHeroDetail(id: number) {
    const hero = catalog.heroes.find(h => h.wID === id);
    if (!hero) throw new BalanceError('英雄不存在');
    return { ...hero, skills:hero.skills.map((sid: number) => ({ ...catalog.skills[sid], ...catalog.tips[sid] })) };
  }

  getArmDetail(id: number) {
    const arm = catalog.arms.find(a => a.dwID === id);
    if (!arm) throw new BalanceError('装备不存在');
    return arm;
  }

  saveDraft(input: unknown) {
    const patch = checked(input);
    this.write('draft.json',patch);
    this.draft = patch;
  }

  private release(input: unknown, accounts: string[], changelog: unknown) {
    const patch = checked(input);
    if (typeof changelog !== 'string' || changelog.length > 2000) throw new BalanceError('日志最多 2000 字');
    this.scanHistory();
    const r = { rev:this.next++, ts:Date.now(), patch, sha256:digest(patch), canary_accounts:accounts, changelog };
    const file = 'releases/rev_' + r.rev + '_' + r.ts + '.json';
    this.write(file,r);
    this.history.set(r.rev,file);
    if (accounts.length) {
      this.write('canary.json',r);
      this.canary = r;
    } else {
      this.write('published.json',r);
      this.published = r;
      this.clearCanary();
    }
    this.write('draft.json',patch);
    this.draft = patch;
    return r;
  }

  publishCanary(accounts: unknown, changelog: unknown, input: unknown = this.draft) {
    if (!Array.isArray(accounts) || !accounts.length || accounts.length > 500 ||
        !accounts.every(a => normalizeAccount(a)))
      throw new BalanceError('请提供有效灰度账号');
    return this.release(input,[...new Set(accounts.map(normalizeAccount))],changelog);
  }

  clearCanary() {
    this.write('canary.json',vanilla);
    this.canary = vanilla;
  }

  publish(changelog: unknown, input: unknown = this.draft) {
    return this.release(input,[],changelog);
  }

  rollback(target: unknown) {
    if (typeof target !== 'number' || (target !== 0 && !this.history.has(target))) throw new BalanceError('历史版本不存在');
    const r = target === 0 ? vanilla : this.read(this.history.get(target)!);
    return this.release(r.patch,[],'回滚至 rev ' + target);
  }

  resolveForAccount(account: string) {
    const is_canary = this.canary.rev > this.published.rev && this.canary.canary_accounts.includes(normalizeAccount(account));
    const { rev, sha256, patch } = is_canary ? this.canary : this.published;
    return { rev, sha256, patch, is_canary };
  }
}
