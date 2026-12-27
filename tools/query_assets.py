#!/usr/bin/env python3
"""Look up Unity assets in ref-assets-index.sqlite (read only)."""
import argparse
import json
import os
import sqlite3
import sys
import time

DB = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'ref-assets-index.sqlite')


def rows(db, sql, *params):
    return [dict(r) for r in db.execute(sql, params)]


def hero(db, key):
    models = rows(db, """SELECT b.path AS bundle,f.id AS file FROM bundles b
        CROSS JOIN files f ON f.bundle=b.id WHERE b.path GLOB 'assets/Res/char_*'
        AND instr(lower(b.path),?) ORDER BY b.path""", key)
    for model in models:
        fid = model.pop('file')
        model['prefabs'] = [r[0] for r in db.execute(
            'SELECT path FROM exports WHERE source=? ORDER BY path', (fid,))]
        model['counts'] = dict(db.execute('''SELECT c.name,count(*) FROM objects o
            JOIN classes c ON c.id=o.class_id WHERE o.file=? GROUP BY o.class_id''', (fid,)))
        model['nodes'] = rows(db, '''SELECT o.path_id AS id,o.name,p.path_id AS parent,
            tr.path_id AS transform FROM objects o JOIN nodes n ON n.object=o.id
            JOIN objects tr ON tr.id=n.transform LEFT JOIN objects p ON p.id=n.parent
            WHERE o.file=? AND o.class_id=1 ORDER BY o.path_id''', fid)
        model['clips'] = rows(db, '''SELECT o.name,c.seconds,c.fps,c.events FROM objects o
            JOIN clips c ON c.object=o.id WHERE o.file=? AND o.class_id=74''', fid)
        for clip in model['clips']:
            clip['events'] = json.loads(clip['events'])
        model['renderers'] = rows(db, '''SELECT o.path_id AS id,c.name AS type,g.path_id AS node,
            r.slot,r.material FROM objects o JOIN classes c ON o.class_id=c.id
            JOIN objects g ON g.id=o.owner LEFT JOIN renderers r ON r.renderer=o.id
            WHERE o.file=? AND o.class_id IN (23,26,96,120,137,199,212)''', fid)
        model['materials'] = rows(db, '''SELECT m.object AS id,o.name,s.name AS shader,m.keywords
            FROM objects o JOIN materials m ON m.object=o.id LEFT JOIN shaders s ON s.object=m.shader
            WHERE o.file=? AND o.class_id=21''', fid)
        for m in model['materials']:
            m['textures'] = dict(db.execute('SELECT slot,texture FROM bindings WHERE material=? AND texture IS NOT NULL',
                                             (m['id'],)))
        model['textures'] = rows(db, '''SELECT o.id,o.name,t.width,t.height,t.format FROM objects o
            JOIN textures t ON t.object=o.id WHERE o.file=? AND o.class_id=28''', fid)
    return models


def effect(db, key, limit):
    matches = rows(db, '''SELECT e.*,b.path AS bundle,o.name FROM effects e
        JOIN objects o ON o.id=e.root JOIN files f ON f.id=o.file JOIN bundles b ON b.id=f.bundle
        WHERE ?='' OR instr(lower(e.path),?) OR instr(lower(o.name),?)
        ORDER BY particles DESC,pixels DESC,root LIMIT ?''', key, key, key, limit)
    for item in matches:
        item['shaders'], item['materials'], item['textures'] = [], [], []
        for r in db.execute('''SELECT o.class_id,o.name,s.name AS shader,t.width,t.height,t.format
            FROM dependencies d JOIN objects o ON o.id=d.object
            LEFT JOIN textures t ON t.object=d.object LEFT JOIN shaders s ON s.object=d.object
            WHERE d.root=? AND o.class_id IN (21,28,48)''', (item.pop('root'),)):
            if r[0] == 48:
                item['shaders'].append(r['shader'])
            elif r[0] == 21:
                item['materials'].append(r['name'])
            else:
                item['textures'].append(dict(name=r['name'], width=r['width'],
                                             height=r['height'], format=r['format']))
    return matches


def shader(db, key):
    matches = rows(db, '''SELECT s.object,s.name,o.name AS asset,b.path AS bundle,f.name AS file
        FROM shaders s JOIN objects o ON o.id=s.object JOIN files f ON f.id=o.file
        JOIN bundles b ON b.id=f.bundle WHERE instr(lower(s.name),?1) OR instr(lower(o.name),?1)
        OR s.object IN (SELECT shader FROM shader_symbols WHERE symbol=?1 COLLATE NOCASE)
        ORDER BY s.name,b.path''', key)
    for item in matches:
        oid = item.pop('object')
        item.update(uniform=[], keyword=[], property=[], fog=[])
        for kind, word in db.execute('SELECT kind,symbol FROM shader_symbols WHERE shader=?', (oid,)):
            item[kind].append(word)
        item['materials'] = rows(db, '''SELECT o.name,f.name AS file,m.keywords FROM materials m
            JOIN objects o ON o.id=m.object JOIN files f ON f.id=o.file WHERE m.shader=?''', oid)
        item['scenes'] = [r[0] for r in db.execute('''SELECT DISTINCT coalesce(sc.path,f.name)
            FROM materials m JOIN renderers r ON r.material=m.object JOIN objects o ON o.id=r.renderer
            JOIN files f ON f.id=o.file LEFT JOIN scenes sc ON sc.file=f.id
            WHERE m.shader=? AND (sc.file IS NOT NULL OR f.name LIKE 'BuildPlayer-%')''', (oid,))]
    return matches


def find(db, key):
    # Match literal substrings, including '_' and '%' in asset names.
    pattern = '%' + key.replace('!', '!!').replace('_', '!_').replace('%', '!%') + '%'
    return rows(db, """WITH hits(id,matched) AS (
        SELECT o.id,n.name FROM names n CROSS JOIN objects o ON o.name=n.name
        WHERE o.name!='' AND n.name LIKE ?1 ESCAPE '!'
        UNION SELECT object,path FROM exports WHERE path LIKE ?1 ESCAPE '!'
        UNION SELECT object,name FROM shaders WHERE name LIKE ?1 ESCAPE '!'
        UNION SELECT atlas,name FROM sprites WHERE name LIKE ?1 ESCAPE '!'
        UNION SELECT o.id,c.name FROM classes c CROSS JOIN files f
            CROSS JOIN objects o ON o.file=f.id AND o.class_id=c.id WHERE c.name=?2 COLLATE NOCASE
        UNION SELECT o.id,s.name FROM objects s JOIN objects o ON o.script=s.id
            WHERE s.class_id=115 AND s.name LIKE ?1 ESCAPE '!'
        UNION SELECT o.id,b.path FROM bundles b CROSS JOIN files f ON f.bundle=b.id
            CROSS JOIN objects o ON o.file=f.id WHERE b.path LIKE ?1 ESCAPE '!' AND o.class_id=142
    )
    SELECT b.path AS bundle,f.name AS file,o.path_id,o.class_id,c.name AS class,s.name AS script,
        coalesce(nullif(o.name,''),g.name,b.path) AS name,group_concat(DISTINCT h.matched) AS matched
    FROM hits h CROSS JOIN objects o ON o.id=h.id JOIN classes c ON c.id=o.class_id
    JOIN files f ON f.id=o.file JOIN bundles b ON b.id=f.bundle LEFT JOIN objects g ON g.id=o.owner
    LEFT JOIN objects s ON s.id=o.script
    GROUP BY o.id ORDER BY b.path,o.path_id""", pattern, key)


def display(cmd, results):
    if cmd == 'stats':
        print(json.dumps(results, indent=2, ensure_ascii=False))
        return
    for item in results:
        if cmd == 'find':
            if item['script']:
                item['class'] += '/' + item['script']
            print('{bundle}\t{file}\t{path_id}\t{class_id} {class}\t{name}\t{matched}'.format(**item))
            continue
        print(item['bundle'], item.get('path', item.get('name', '')))
        for key in sorted(item, key=lambda k: k == 'nodes'):
            value = item[key]
            if key in ('bundle', 'path'):
                continue
            if key == 'nodes':
                print('  nodes (id <- parent, 0 = root)')
                print('\n'.join(f"    {n['id']} <- {n['parent'] or 0}  {n['name']}" for n in value))
            elif key == 'textures':
                print('  textures', ', '.join(f"{t.get('id','')} {t['name']} {t['width']}x{t['height']} fmt={t['format']}"
                                              for t in value))
            elif value and isinstance(value, list) and isinstance(value[0], dict):
                print(' ', key)
                for row in value:
                    print('   ', '  '.join(f'{k}={v}' for k, v in row.items() if v != '' and v != []))
            else:
                print(' ', key, json.dumps(value, ensure_ascii=False))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--json', action='store_true')
    parser.add_argument('--time', action='store_true', help='report database and query time to stderr')
    commands = parser.add_subparsers(dest='cmd', required=True)
    for cmd in ('stats', 'hero', 'effect', 'shader', 'find'):
        sub = commands.add_parser(cmd)
        for option in ('--json', '--time'):
            sub.add_argument(option, action='store_true', default=argparse.SUPPRESS)
        if cmd == 'effect':
            sub.add_argument('keyword', nargs='?', default='')
            sub.add_argument('--top-heavy', type=int, help='rank by emitter count then unique texture pixels')
        elif cmd != 'stats':
            sub.add_argument('keyword')
    args = parser.parse_args()
    if args.cmd == 'effect' and ((not args.keyword and args.top_heavy is None) or
                                 (args.top_heavy is not None and args.top_heavy <= 0)):
        parser.error('effect requires a keyword or --top-heavy N (N > 0)')
    if not os.path.isfile(DB):
        parser.error('run python3 tools/build_assets_index.py first')
    start = time.perf_counter()
    db = sqlite3.connect('file:' + DB + '?mode=ro', uri=True)
    db.row_factory = sqlite3.Row
    if args.cmd == 'stats':
        result = json.loads(db.execute("SELECT value FROM meta WHERE key='stats'").fetchone()[0])
        if result['rows']['parse_errors']:
            result['errors'] = rows(db, '''SELECT b.path,e.error FROM parse_errors e
                                           JOIN bundles b ON b.id=e.bundle''')
    elif args.cmd == 'effect':
        result = effect(db, args.keyword.lower(), args.top_heavy or -1)
    else:
        result = {'hero': hero, 'shader': shader, 'find': find}[args.cmd](db, args.keyword.lower())
    db.close()
    if args.time:
        print(f'{(time.perf_counter()-start)*1000:.3f} ms', file=sys.stderr)
    if args.json:
        print(json.dumps(result, ensure_ascii=False, separators=(',', ':')))
    else:
        display(args.cmd, result)


if __name__ == '__main__':
    main()
