#!/usr/bin/env python3
"""Read Unity 4.x Android assets into an atomically published metadata index."""
import argparse
import hashlib
import json
import lzma
import os
from pathlib import Path
import re
import sqlite3
import struct
import sys
import tempfile
import time
import zipfile
import zlib
from collections import defaultdict
from functools import lru_cache

import dump_game_assets as unity
from dump_game_assets import read_aligned_str as string
from dump_ui_typetree import DEFAULT_APK, REPO_ROOT

HD = REPO_ROOT.parent / 'qmcs.hd.HDScenes.unity3d'
DB = REPO_ROOT / 'ref-assets-index.sqlite'
RES, DATA = 'assets/Res/', 'assets/bin/Data/'
RENDERERS = {23, 26, 96, 120, 137, 199, 212}
CLASSES = dict(unity.CLASS_ID_NAMES)
CLASSES.update({
    5: 'TimeManager', 11: 'AudioManager', 12: 'ParticleAnimator', 13: 'InputManager',
    19: 'Physics2DSettings', 47: 'QualitySettings', 55: 'PhysicsManager',
    78: 'TagManager', 81: 'AudioListener', 94: 'ScriptMapper', 98: 'DelayedCallManager',
    116: 'MonoManager', 126: 'NavMeshProjectSettings', 129: 'PlayerSettings',
    149: 'NetworkManager', 155: 'MasterServerInterface', 192: 'OcclusionArea',
    15: 'EllipsoidParticleEmitter', 26: 'ParticleRenderer',
    27: 'Texture', 29: 'OcclusionCullingSettings', 30: 'GraphicsSettings',
    64: 'MeshCollider', 76: 'WorldParticleCollider', 82: 'AudioSource',
    87: 'MeshParticleEmitter', 89: 'Cubemap', 90: 'Avatar', 92: 'GUILayer',
    96: 'TrailRenderer', 104: 'RenderSettings', 108: 'Light', 119: 'Projector',
    120: 'LineRenderer', 124: 'FlareLayer', 127: 'LevelGameManager',
    134: 'PhysicMaterial', 136: 'CapsuleCollider', 137: 'SkinnedMeshRenderer',
    141: 'BuildSettings', 150: 'PreloadData', 157: 'LightmapSettings',
    194: 'NavMesh', 195: 'NavMeshAgent', 196: 'NavMeshSettings',
    197: 'LightProbes', 208: 'NavMeshObstacle', 212: 'SpriteRenderer',
    213: 'Sprite', 220: 'LightProbeGroup',
})
NAMED = {21, 28, 43, 48, 49, 62, 72, 74, 83, 84, 89, 90, 91, 115, 128,
         134, 142, 150, 152, 156, 184, 187, 194, 197, 213, 221}
SCHEMA = """
CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT);
CREATE TABLE bundles(id INTEGER PRIMARY KEY, path TEXT UNIQUE, size INTEGER, kind TEXT);
CREATE TABLE entries(path TEXT PRIMARY KEY, bundle INTEGER, size INTEGER, compressed INTEGER, crc32 INTEGER);
CREATE TABLE parse_errors(bundle INTEGER PRIMARY KEY, error TEXT);
CREATE TABLE files(id INTEGER PRIMARY KEY, bundle INTEGER, name TEXT, version TEXT, size INTEGER);
CREATE TABLE classes(id INTEGER PRIMARY KEY, name TEXT);
CREATE TABLE objects(id INTEGER PRIMARY KEY, file INTEGER, path_id INTEGER, class_id INTEGER,
                     name TEXT, size INTEGER, owner INTEGER, script INTEGER);
CREATE TABLE exports(path TEXT, object INTEGER, source INTEGER);
CREATE TABLE sprites(atlas INTEGER, name TEXT, material INTEGER, x INTEGER, y INTEGER, width INTEGER, height INTEGER);
CREATE TABLE scenes(file INTEGER PRIMARY KEY, path TEXT);
CREATE TABLE nodes(object INTEGER PRIMARY KEY, transform INTEGER, parent INTEGER);
CREATE TABLE clips(object INTEGER PRIMARY KEY, seconds REAL, fps REAL, events TEXT);
CREATE TABLE textures(object INTEGER PRIMARY KEY, width INTEGER, height INTEGER, format INTEGER);
CREATE TABLE shaders(object INTEGER PRIMARY KEY, name TEXT);
CREATE TABLE shader_symbols(shader INTEGER, kind TEXT, symbol TEXT, PRIMARY KEY(shader,kind,symbol)) WITHOUT ROWID;
CREATE TABLE materials(object INTEGER PRIMARY KEY, shader INTEGER, keywords TEXT);
CREATE TABLE bindings(material INTEGER, slot TEXT, texture INTEGER);
CREATE TABLE renderers(renderer INTEGER, slot INTEGER, material INTEGER);
CREATE TABLE dependencies(root INTEGER, object INTEGER, PRIMARY KEY(root,object)) WITHOUT ROWID;
CREATE TABLE effects(root INTEGER PRIMARY KEY, path TEXT, particles INTEGER, pixels INTEGER, preload_particles INTEGER);
"""
INDEXES = """
CREATE INDEX by_name ON objects(name) WHERE name!='';
CREATE TABLE names AS SELECT DISTINCT name FROM objects WHERE name!='';
CREATE INDEX by_symbol ON shader_symbols(symbol COLLATE NOCASE);
CREATE INDEX by_script_name ON objects(name) WHERE class_id=115;
CREATE INDEX by_bundle ON files(bundle);
CREATE INDEX by_source ON exports(source);
CREATE INDEX by_renderer ON renderers(renderer);
CREATE INDEX by_file ON objects(file,class_id);
CREATE INDEX by_script ON objects(script) WHERE script IS NOT NULL;
CREATE INDEX by_export ON exports(object);
CREATE INDEX by_material ON renderers(material);
CREATE INDEX by_shader ON materials(shader);
CREATE INDEX by_binding ON bindings(material);
CREATE INDEX by_cost ON effects(particles DESC,pixels DESC,root);
CREATE VIEW distribution AS
 SELECT f.bundle,o.class_id,c.name,count(*) AS count FROM objects o
 JOIN files f ON f.id=o.file JOIN classes c ON c.id=o.class_id GROUP BY f.bundle,o.class_id;
"""


def u32(buf, pos):
    return struct.unpack_from('<I', buf, pos)[0]


def array_end(buf, pos, stride):
    return pos + 4 + stride * u32(buf, pos)


def animation(buf, p):
    """Unity 4.6 legacy curves, generic muscle time range and AnimationEvents."""
    mode = u32(buf, p)
    p += 8
    duration = 0.0
    for stride in (52, 0, 40, 40, 16, 12):  # rotation, packed, position, scale, float, PPtr
        count = u32(buf, p)
        p += 4
        for _ in range(count):
            if stride == 0:
                _, p = string(buf, p)
                # PackedIntVector time deltas in hundredths of a second.
                n = u32(buf, p)
                end = array_end(buf, p + 4, 1)
                packed = int.from_bytes(buf[p+8:end], 'little')
                p = (end + 3) & ~3
                bits = buf[p]
                ticks = sum((packed >> (i * bits)) & ((1 << bits) - 1) for i in range(n))
                duration = max(duration, ticks / 100)
                p = (array_end(buf, p + 8, 1) + 3) & ~3  # quaternion data
                p = ((array_end(buf, p + 12, 1) + 3) & ~3) + 12  # slopes, wrap modes
                continue
            end = array_end(buf, p, stride)
            if u32(buf, p):
                duration = max(duration, struct.unpack_from('<f', buf, end-stride)[0])
            _, p = string(buf, end if stride == 12 else end + 8)
            if stride in (16, 12):
                _, p = string(buf, p)
                p += 12
    fps = struct.unpack_from('<f', buf, p)[0]
    # Fixed HumanPose + transforms precede the streamed, dense and constant clips.
    p = array_end(buf, p + 1108, 4) + 20
    p = array_end(buf, p, 4)
    p = array_end(buf, p, 4)
    p = array_end(buf, p, 12)  # ValueArrayConstant
    if mode != 1:
        start, stop = struct.unpack_from('<ff', buf, p)
        duration = stop - start
    p = array_end(buf, p + 24, 4)  # indices
    p = array_end(buf, p, 8) + 12  # value deltas and flags
    p = array_end(buf, p, 20)  # generic bindings
    p = array_end(buf, p, 8)  # PPtr mapping
    events = []
    count = u32(buf, p)
    p += 4
    for _ in range(count):
        t = struct.unpack_from('<f', buf, p)[0]
        fn, p = string(buf, p + 4)
        data, p = string(buf, p)
        file_id, pid, value, number, options = struct.unpack_from('<iifii', buf, p)
        events.append(dict(time=t, function=fn, data=data, ref=[file_id, pid],
                           float=value, integer=number, options=options))
        p += 20
    if p != len(buf) or not fps > 0 or not duration >= 0:
        raise ValueError(f'clip layout: {p}/{len(buf)}, {duration}s @ {fps}')
    return duration, fps, json.dumps(events, ensure_ascii=False)


@lru_cache(maxsize=128)
def shader(text):
    text = re.sub(r'//[^\n]*|/\*[\s\S]*?\*/', '', text)
    name = re.search(r'\bShader\s*"([^"]+)"', text)
    if not name:
        raise ValueError('missing ShaderLab name')
    symbols = {
        'uniform': sorted(set(re.findall(
            r'\buniform\s+(?:(?:lowp|mediump|highp)\s+)?\w+\s+(\w+)', text))),
        'keyword': sorted({k for block in re.findall(r'\bKeywords\s*\{([^}]*)\}', text)
                           for k in re.findall(r'"([^"]+)"', block)}),
        'property': sorted(set(re.findall(r'(?m)^\s*(?:\[[^\n]*?\]\s*)*(\w+)\s*\(\s*"', text))),
        'fog': sorted({' '.join(m.split()) for m in re.findall(r'\bFog\s*\{[^}]*\}', text)}),
    }
    return name[1], symbols


def index_file(db, bundle, path, name, data, ids, atlas_scripts):
    sf = unity.SerializedFileV9(name, data)
    if sf.file_size != len(data) or sf.big_id_enabled or sf.endian:
        raise ValueError(f'{name}: invalid size or unsupported path ID/endian')

    # CAB basenames are the external PPtr keys. Keep the standalone HD namespace
    # separate, except for the APK's built-in engine resources.
    def file_key(key):
        base = key.rsplit('/', 1)[-1].lower()
        if path == HD.name and base.startswith('buildplayer-'):
            base = 'hd/' + base
        return ids.setdefault(base, len(ids) + 1)

    fid = file_key(name)
    db.execute('INSERT INTO files VALUES(?,?,?,?,?)', (fid, bundle, name, sf.unity_version, len(data)))
    bases = [fid << 32] + [file_key(e['pathName']) << 32 for e in sf.externals]

    # Object ID packs the file key and the original 32 bits of the signed PathID.
    def ref(buf, p):
        file_id, pid = struct.unpack_from('<II', buf, p)
        return bases[file_id] + pid if pid else None

    hero = path.startswith(RES + 'char_')
    effect = path in (RES + 'effect_high.bytes', RES + 'effect_low.bytes')
    atlas_scripts.update(bases[0] + pid for pid, (cid, buf) in sf.objects.items()
                         if cid == 115 and string(buf, 0)[0] == 'UIAtlas')
    rows = defaultdict(list)
    owners, parents, emitters = {}, {}, []
    for pid, (cid, buf) in sf.objects.items():
        oid = bases[0] + (pid & 0xffffffff)
        label, script = '', None
        if cid in NAMED:
            label, p = string(buf, 0)
        if cid == 1:
            label, _ = string(buf, array_end(buf, 0, 12) + 4)
            for off in range(8, 8 + 12 * u32(buf, 0), 12):
                owners[ref(buf, off)] = oid
        elif cid == 114:
            script = ref(buf, 12)
            label, p = string(buf, 20)
            if script in atlas_scripts:
                material = ref(buf, p)
                count = u32(buf, p+8)
                p += 12
                for _ in range(count):
                    sprite, p = string(buf, p)
                    rows['sprites'].append((oid, sprite, material, *struct.unpack_from('<4i', buf, p)))
                    p += 48  # rect, border and padding
        elif cid == 4 and (hero or effect):
            parents[oid] = ref(buf, array_end(buf, 48, 8))
        elif cid in (15, 87, 198) and effect:
            emitters.append(ref(buf, 0))
        elif cid in RENDERERS:
            for slot in range(u32(buf, 28)):
                rows['renderers'].append((oid, slot, ref(buf, 32 + slot * 8)))
        elif cid == 28:
            rows['textures'].append((oid, *struct.unpack_from('<ii4xi', buf, p)))
        elif cid == 74 and hero:
            rows['clips'].append((oid, *animation(buf, p)))
        elif cid == 48:
            declared, symbols = shader(string(buf, p)[0])
            rows['shaders'].append((oid, declared))
            rows['shader_symbols'].extend((oid, kind, word)
                                          for kind, words in symbols.items() for word in words)
        elif cid == 21:
            target = ref(buf, p)
            count = u32(buf, p + 8)
            p += 12
            keywords = []
            for _ in range(count):
                word, p = string(buf, p)
                keywords.append(word)
            rows['materials'].append((oid, target, ' '.join(keywords)))
            count = u32(buf, p + 4)  # custom render queue, then m_TexEnvs
            p += 8
            for _ in range(count):
                slot, p = string(buf, p)
                rows['bindings'].append((oid, slot, ref(buf, p)))
                p += 24
        elif cid == 141:
            p = 4
            for i in range(u32(buf, 0)):
                scene, p = string(buf, p)
                rows['scenes'].append((file_key('level' + str(i)), scene))
        elif cid in (142, 147):
            if cid == 142:
                preload = p + 4
                p = array_end(buf, p, 8)
            else:
                p = 0
            count = u32(buf, p)
            p += 4
            for _ in range(count):
                key, p = string(buf, p)
                if cid == 142:
                    start, size = struct.unpack_from('<II', buf, p)
                    p += 8
                root = ref(buf, p)
                p += 8
                rows['exports'].append((key, root, fid))
                if effect:
                    # Unity's dependency slice also includes materials used by scripts.
                    deps = {ref(buf, preload + 8*i) for i in range(start, start+size)}
                    rows['dependencies'].extend((root, dep) for dep in deps if dep)
        rows['objects'].append((oid, fid, pid, cid, label, len(buf), script))

    db.executemany('INSERT INTO objects VALUES(?,?,?,?,?,?,?,?)',
                   ((*r[:6], owners.get(r[0]), r[6]) for r in rows.pop('objects')))
    for tr, parent in parents.items():
        rows['nodes'].append((owners[tr], tr, owners[parent] if parent else None))
    if effect:
        ancestors = {go: parent for go, _, parent in rows['nodes']}
        counts = dict.fromkeys((root for _, root, _ in rows['exports']), 0)
        for go in emitters:
            seen = set()
            while go:
                if go in seen:
                    raise ValueError(f'cycle at {go}')
                seen.add(go)
                if go in counts:
                    counts[go] += 1
                go = ancestors[go]
        for key, root, _ in rows['exports']:
            rows['effects'].append((root, key, counts[root], 0, 0))
    for table, values in rows.items():
        if values:
            params = ','.join('?' * len(values[0]))
            db.executemany(f'INSERT INTO {table} VALUES({params})', values)


def scan(db, apk):
    groups = defaultdict(list)
    for entry in apk.infolist():
        if entry.filename.startswith((RES, DATA)):
            groups[re.sub(r'\.split\d+$', '', entry.filename)].append(entry)
    groups[HD.name] = []
    ids, atlas_scripts = {}, set()
    # Data prefabs reference MonoScripts in sharedassets0.
    paths = sorted(groups, key=lambda path: path != DATA + 'sharedassets0.assets')
    for bid, path in enumerate(paths, 1):
        parts = groups[path]
        size = sum(e.file_size for e in parts) if parts else HD.stat().st_size
        db.execute('INSERT INTO bundles VALUES(?,?,?,?)', (bid, path, size, 'unknown'))
        db.executemany('INSERT INTO entries VALUES(?,?,?,?,?)',
                       ((e.filename, bid, e.file_size, e.compress_size, e.CRC) for e in parts))
        db.execute('SAVEPOINT package')
        try:
            if parts and (len(parts) > 1 or parts[0].filename != path):
                parts.sort(key=lambda e: int(e.filename.rsplit('.split', 1)[1]))
                if any(e.filename != f'{path}.split{i}' for i, e in enumerate(parts)):
                    raise ValueError('non-contiguous split files')
            data = b''.join(apk.read(e) for e in parts) if parts else HD.read_bytes()
            if data.startswith((b'UnityRaw\0', b'UnityWeb\0')):
                kind = data[:8].decode()
                cabs = unity.extract_unity_bundle(data)
                if not cabs:
                    raise ValueError('empty Unity bundle')
            elif path.endswith(('.dll', '.resS', '.png', '.xml', '.txt')):
                kind = Path(path).suffix[1:]
                cabs = {}
            else:
                kind = 'SerializedFile'
                cabs = {Path(path).name: data}
            db.execute('UPDATE bundles SET kind=? WHERE id=?', (kind, bid))
            for name, buf in cabs.items():
                index_file(db, bid, path, name, buf, ids, atlas_scripts)
            del data, cabs
        except (ValueError, IndexError, KeyError, struct.error, lzma.LZMAError,
                zipfile.BadZipFile, zlib.error, sqlite3.IntegrityError) as exc:
            db.execute('ROLLBACK TO package')
            message = f'{type(exc).__name__}: {exc}'
            db.execute('INSERT INTO parse_errors VALUES(?,?)', (bid, message))
            print(f'{path}: {message}', file=sys.stderr)
        db.execute('RELEASE package')


def finish(db):
    db.executescript(INDEXES)
    ids = db.execute('SELECT DISTINCT class_id FROM objects')
    db.executemany('INSERT INTO classes VALUES(?,?)',
                   ((i, CLASSES.get(i, f'Class_{i}')) for i, in ids))
    db.execute('''UPDATE effects SET pixels=coalesce((
        SELECT sum(width*height) FROM dependencies d JOIN textures t ON t.object=d.object
        WHERE d.root=effects.root),0)''')
    db.execute('''UPDATE effects SET preload_particles=(
        SELECT count(*) FROM dependencies d JOIN objects o ON o.id=d.object
        WHERE d.root=effects.root AND o.class_id IN (15,87,198))''')
    coverage = {}
    for group, prefix in [('Res', RES), ('Data', DATA), ('external', HD.name)]:
        total, errors = db.execute('''SELECT count(*),count(e.bundle) FROM bundles b
            LEFT JOIN parse_errors e ON e.bundle=b.id WHERE path GLOB ?''', (prefix+'*',)).fetchone()
        entries = db.execute('SELECT count(*) FROM entries WHERE path GLOB ?', (prefix+'*',)).fetchone()[0]
        coverage[group] = dict(bundles=total, success=total-errors, errors=errors,
                               apk_entries=entries, success_pct=round(100*(total-errors)/total, 4))
    tables = db.execute("SELECT name FROM sqlite_master WHERE type='table'")
    counts = {t: db.execute(f'SELECT count(*) FROM {t}').fetchone()[0] for t, in tables}
    counts['meta'] += 1  # include stats itself
    missing = db.execute('SELECT path FROM scenes LEFT JOIN files ON files.id=scenes.file WHERE files.id IS NULL')
    stats = dict(coverage=coverage, rows=counts, missing_levels=[r[0] for r in missing],
                 null_exports=db.execute('SELECT count(*) FROM exports WHERE object IS NULL').fetchone()[0])
    db.execute("INSERT INTO meta VALUES('stats',?)", (json.dumps(stats),))
    print(json.dumps(stats))
    return counts['parse_errors']


def fingerprint():
    h = hashlib.sha256()
    for path in (DEFAULT_APK, HD, Path(__file__), Path(unity.__file__)):
        h.update(struct.pack('<Q', path.stat().st_size))
        with path.open('rb') as f:
            for block in iter(lambda: f.read(1024*1024), b''):
                h.update(block)
    return h.hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--skip-if-fresh', action='store_true', help='check input and parser SHA-256')
    args = parser.parse_args()
    start = time.perf_counter()
    digest = fingerprint()
    if args.skip_if_fresh and DB.exists():
        db = sqlite3.connect(DB.as_uri() + '?mode=ro', uri=True)
        fresh = db.execute("""SELECT 1 FROM meta WHERE key='sha256' AND value=?
                            AND NOT EXISTS (SELECT 1 FROM parse_errors)""", (digest,)).fetchone()
        db.close()
        if fresh:
            print(f'Fresh: {DB.name} ({time.perf_counter()-start:.3f}s)')
            return 0

    with tempfile.TemporaryDirectory(dir=DB.parent) as tmp:
        target = Path(tmp) / DB.name
        db = sqlite3.connect(target)
        try:
            db.executescript('PRAGMA journal_mode=MEMORY; PRAGMA temp_store=MEMORY;' + SCHEMA)
            db.execute("INSERT INTO meta VALUES('sha256',?)", (digest,))
            with zipfile.ZipFile(DEFAULT_APK) as apk:
                scan(db, apk)
            errors = finish(db)
            db.commit()
        finally:
            db.close()
        os.replace(target, DB)
    print(f'{DB.name}: {DB.stat().st_size/2**20:.2f} MiB in {time.perf_counter()-start:.3f}s')
    return int(bool(errors))


if __name__ == '__main__':
    sys.exit(main())
