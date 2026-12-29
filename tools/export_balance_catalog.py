"""Export the immutable balance editor catalog from decoded TDR records."""
import json
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZipFile

if __package__:
    from .dump_game_assets import SerializedFileV9, extract_unity_bundle, read_aligned_str
else:
    from dump_game_assets import SerializedFileV9, extract_unity_bundle, read_aligned_str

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


def equipment_icons(original):
    with ZipFile(ROOT.parent / 'game-adventure-v55-merged-a16.apk') as apk:
        bundles = extract_unity_bundle(apk.read('assets/Res/MapDict.bytes'))
        table = SerializedFileV9('MapDict', next(iter(bundles.values())))
        for class_id, data in table.objects.values():
            if class_id != 49:  # TextAsset
                continue
            name, pos = read_aligned_str(data, 0)
            if name == 'ResMapDict':
                size = int.from_bytes(data[pos:pos + 4], 'little')
                entries = ET.fromstring(data[pos + 4:pos + 4 + size])
                break
        else:
            raise ValueError('Missing ResMapDict TextAsset')
        wanted = original | {'equ_zlzfr', 'equ_zlzjr'} | {f'Equ_{i}' for i in range(1, 141)}
        icons = set()
        for entry in entries:
            key = entry.findtext('m_strKey')
            package = entry.findtext('m_strTDR') or ''
            if key and (key in wanted or key.startswith('zszb_')) and package.startswith('Item_'):
                if f'assets/Res/{package}.bytes' in apk.NameToInfo:
                    icons.add(key)
        if wanted - icons:
            raise ValueError(f'Missing equipment icons: {sorted(wanted - icons)}')
        return sorted(icons)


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
    wares = {r['dwID']: r for r in records('WareDesc')}
    vroles = []
    groups = {}
    for arm in arms:
        arm['szIcon'] = wares[arm['dwID']]['szIcon']
        if arm['dwID'] < 5000 and arm['dwSkillVirtualRoleID'] > 0:
            vroles.append(dict(pick(arm, 'dwSkillVirtualRoleID stSkillInfo szDescription'),
                               sourceArmId=arm['dwID'], sourceName=arm['szName']))
        arm['ComposePartList'] = [p for p in arm['ComposePartList'] if p]
        arm['astBuffList'] = [b for b in arm['astBuffList'] if any(b.values())]
        for buff in arm['astBuffList']:
            if buff['iBuffID']:
                groups.setdefault(buff['iID'], []).append(dict(pick(arm, 'dwID szName'), **pick(buff, 'iPriority iBuffID')))
    shops = [r for r in records('PVPShopDesc') if r['iMapID'] in (1, 1902, 1908)]
    buffs = {r['iId']: pick(r, 'szDesc iBuffTime iTriggerIntParams1 iTriggerIntParams2 iTriggerIntParams3') for r in records('BuffDesc')}
    occupied = sorted({r['dwID'] for r in wares.values()
                       if 9000 <= r['dwID'] <= 9999 or 50000 <= r['dwID'] <= 59999})
    catalog = dict(heroes=list(heroes.values()), skills=skills, tips=tips, arms=arms,
                   icons=equipment_icons({a['szIcon'] for a in arms}), vroles=vroles,
                   groups=groups, shops=shops, buffs=buffs, occupied=occupied)
    OUTPUT.parent.mkdir(exist_ok=True)
    OUTPUT.write_text(json.dumps(catalog, ensure_ascii=False, separators=(',', ':')) + '\n', encoding='utf8')
    print({k: len(v) for k, v in catalog.items()}, 'SkillPhase', len(phases), 'bytes', OUTPUT.stat().st_size)


if __name__ == '__main__':
    export()
