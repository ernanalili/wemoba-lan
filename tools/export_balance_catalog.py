"""Export the immutable balance editor catalog from decoded TDR records."""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / 'server/assets/balance_base_catalog.json'


def records(name):
    src = ROOT / 'ref-assets-dump/tables' / (name + '.json')
    if not src.exists():
        src = Path('/tmp/wemoba-plan/tdr') / src.name
    data = json.loads(src.read_text(encoding='utf8'))
    rows = data['records']
    if name in ('SkillDesc', 'SkillPhase') and data.get('pruned_zero_substructs'):
        # A zero slot can precede a live effect. Restore exact array indices from
        # the lossless export, only after checking every non-empty slot matches.
        raw = Path('/tmp/wemoba-plan/tdr') / src.name
        full = {r['iId']: r for r in json.loads(raw.read_text(encoding='utf8'))['records']}
        for row in rows:
            other = full[row['iId']]
            dest = row.get('stDefaultPhase', row)
            effects = other.get('stDefaultPhase', other)['astEffect']
            if dest['astEffect'] != [e for e in effects if any(
                    any(v) if isinstance(v, list) else v for v in e.values())]:
                raise ValueError(f"Mismatched {name} effects for {row['iId']}")
            dest['astEffect'] = effects
    return rows


def pick(row, fields):
    return {key: row[key] for key in fields.split()}


def phase(row):
    effects = [pick(e, 'bEffecType iPhyCoe iMagicCoe iSkillCoe param')
               for e in row['astEffect'][:max(1, row['bEffectNum'])]]
    return dict(pick(row, 'iId iAttackPercent_D4 iRange'), effects=effects)


def export():
    phases = {r['iId']: phase(r) for r in records('SkillPhase')}
    tips = {r['iSkillID']: pick(r, 'iHeroID szSkillName szSkillTips') for r in records('SkillTips')}
    heroes = {r['wID']: dict(pick(r, 'wID szName szAppellation'), skills=[]) for r in records('HeroDesc')}
    skills = {}
    for r in records('SkillDesc'):
        sid = r['iId']
        if sid in skills:
            continue  # GameDataMgr keeps the first record
        skill = pick(r, 'iId iRole szName iCoolDown iCoolDownExt iConsume iDist')
        skill['phases'] = [phase(r['stDefaultPhase'])] + [phases[p] for p in r['phases'] if p and p in phases]
        skills[sid] = skill
        for hero in {r['iRole'], tips.get(sid, {}).get('iHeroID')}:
            if hero in heroes:
                heroes[hero]['skills'].append(sid)
    arms = records('PVPArmDesc')
    groups = {}
    for arm in arms:
        arm['ComposePartList'] = [p for p in arm['ComposePartList'] if p]
        arm['astBuffList'] = [b for b in arm['astBuffList'] if any(b.values())]
        for buff in arm['astBuffList']:
            if buff['iBuffID']:
                groups.setdefault(buff['iID'], []).append(dict(pick(arm, 'dwID szName'), **pick(buff, 'iPriority iBuffID')))
    shops = [r for r in records('PVPShopDesc') if r['iMapID'] in (1, 1902, 1908)]
    buffs = {r['iId']: pick(r, 'szDesc iBuffTime iTriggerIntParams1 iTriggerIntParams2 iTriggerIntParams3') for r in records('BuffDesc')}
    occupied = sorted({r['dwID'] for r in records('WareDesc')
                       if 9000 <= r['dwID'] <= 9999 or 50000 <= r['dwID'] <= 59999})
    catalog = dict(heroes=list(heroes.values()), skills=skills, tips=tips, arms=arms,
                   groups=groups, shops=shops, buffs=buffs, occupied=occupied)
    OUTPUT.parent.mkdir(exist_ok=True)
    OUTPUT.write_text(json.dumps(catalog, ensure_ascii=False, separators=(',', ':')) + '\n', encoding='utf8')
    print({k: len(v) for k, v in catalog.items()}, 'SkillPhase', len(phases), 'bytes', OUTPUT.stat().st_size)


if __name__ == '__main__':
    export()
