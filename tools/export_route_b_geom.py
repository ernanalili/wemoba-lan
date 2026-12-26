#!/usr/bin/env python3
"""Bake WMAP v1 from v19. All Unity/TDR decoding stays offline."""
import argparse
from collections import defaultdict
from hashlib import sha256
import json
import math
from pathlib import Path
from struct import pack, unpack_from, iter_unpack

from dump_game_assets import ApkUnityArchive, SerializedFileV9, extract_unity_bundle

ROOT = Path(__file__).resolve().parents[1] / 'client-patch'
OUT = ROOT / 'data/route-b'
APK = ROOT / 'out/wemoba-lan-v19-unified-signed.apk'
MAPS = [('bigmap', 1902, 'moba3_HD', 80520, 1145, 42, 34),
        ('classicmap', 1901, 'moba_HD', 1090, 438, 27, 14),
        ('moba4', 1908, 'level20', 190, 154, 8, 8),
        ('map1', 1, 'map1', 28710, 109, 4, 4)]
CELL = 50000


def check(ok, detail):
    if not ok:
        raise ValueError(detail)


def integer(b, p=0):
    return unpack_from('<i', b, p)[0]


def name(b, p=0):
    return b[p+4:p+4+integer(b, p)].decode()


def objects(raw):
    return SerializedFileV9('', raw).objects


def bundle(apk, path):
    return extract_unity_bundle(apk.zf.read('assets/Res/' + path))


def heroes(apk):
    tables = {}
    for raw in bundle(apk, 'Tdr.bytes').values():
        for cid, b in objects(raw).values():
            if cid != 49 or name(b) not in ('HeroDesc', 'HeroSkinDesc'):
                continue
            t = b[8+((integer(b)+3) & ~3):]
            stride, count = unpack_from('<II', t, 8)
            tables[name(b)] = {unpack_from('<H', t, p)[0]: t[p:p+stride]
                               for p in range(140, 140+stride*count, stride)}
    # This Unity build strips all CapsuleCollider getters. Preserve each
    # visual skin's actual float dimensions separately from the logic hash.
    cache, capsules = {}, {}
    for sid, skin in sorted(tables['HeroSkinDesc'].items()):
        model = skin[66:322].split(b'\0')[0].decode().lower()
        if '/' not in model:
            continue
        folder, prefab = model.split('/')[-2:]
        path = 'char_' + folder + '.bytes'
        if 'assets/Res/' + path not in apk.namelist:
            continue
        if path not in cache:
            caps = {}
            for raw in bundle(apk, path).values():
                data = objects(raw)
                for cid, b in data.values():
                    if cid == 136:
                        go = data[integer(b, 4)][1]
                        key = name(go, 8+12*integer(go)).lower()
                        caps[key] = b[20:44]  # radius, height, direction, center.xyz
            cache[path] = caps
        if prefab in cache[path]:
            capsules[sid] = cache[path][prefab]
    check(len(capsules) == 213, "incomplete skin capsule table")
    result = {}
    for hero, row in sorted(tables['HeroDesc'].items()):
        sid = integer(row, 4242)
        check((sid in capsules) == (hero != 31), hero)
        result[hero] = -1 if hero == 31 else round(unpack_from('<f', capsules[sid])[0]*1000)*10
    check(len(result) == 101 and result[62] == 9800 and result[42] == 8700
          and all(r > 0 or (k, r) == (31, -1) for k, r in result.items()), result)
    return result, b"".join(pack("<i", sid)+cap for sid, cap in capsules.items())


def world(data, transform, point):
    while transform:
        b = data[transform][1]
        x, y, z, w, a, c, d, sx, sy, sz = unpack_from('<10f', b, 8)
        u, v, t = point[0]*sx, point[1]*sy, point[2]*sz
        i, j, k = 2*(y*t-z*v), 2*(z*u-x*t), 2*(x*v-y*u)
        point = (a+u+w*i+y*k-z*j, c+v+w*j+z*i-x*k, d+t+w*k+x*j-y*i)
        transform = integer(b, -4)
    return point


def grass(data, scripts):
    zones = []
    for cid, b in data.values():
        check(cid != 208, 'NavMeshObstacle')
        if cid != 114:
            continue
        script = scripts[unpack_from('<ii', b, 12)]
        check(script != 'ObstacleCtrl', script)
        if script != 'GrassTriggerObj' or not b[8]:
            continue
        go = data[integer(b, 4)][1]
        tr = integer(go, 12)
        parent = tr
        while parent:
            t = data[parent][1]
            if not data[integer(t, 4)][1][-1]:
                break
            parent = integer(t, -4)
        if parent:
            continue
        for kind, _, pid in iter_unpack('<iii', go[4:4+integer(go)*12]):
            if kind != 65:
                continue
            box = data[pid][1]
            if not box[17]:
                continue
            sx, _, sz, x, y, z = unpack_from('<6f', box, 20)
            cx, _, cz = world(data, tr, (x, y, z))
            def axis(dx, dz):
                a, _, c = world(data, tr, (x+dx, y, z+dz))
                return round((a-cx)*10000), round((c-cz)*10000)
            u, w = axis(sx/2, 0)
            v, t = axis(0, sz/2)
            hu = math.isqrt(u*u+w*w)
            ux, uz = int(u*10000/hu), int(w*10000/hu)
            hv = max(math.isqrt(v*v+t*t), abs(t*ux-v*uz)//10000)
            trigger = integer(b, 24)
            check(0 < trigger < 64 and min(hu, hv) > 0, trigger)
            zones.append((trigger, round(cx*10000), round(cz*10000),
                          ux, uz, -uz, ux, max(100, hu), max(100, hv)))
    return sorted(zones, key=lambda g: g[:3]+g[7:]+g[3:7])


def polygons(nav, ground):
    # Unity 4.7 Detour v13, 104-byte header, 36-byte dtPoly. Clockwise in XZ.
    check(nav[16:20] == b'TESM', 'nav set')
    polys, seams = [], defaultdict(set)
    pos = 56
    for _ in range(integer(nav, 24)):
        length = integer(nav, pos+4)
        tile = nav[pos+8:pos+8+length]
        pos += length+8
        check(tile[:8] == b'VAND\r\0\0\0', 'tile')
        count, nv = unpack_from('<II', tile, 24)
        vertices = []
        for x, y, z in iter_unpack('<fff', tile[104:104+12*nv]):
            check(int((y+0.0001)*1000)*10 in ((190, 1190) if ground == 190 else (ground,)), y)
            vertices.append((round(x*10000), round(z*10000)))
        base = len(polys)
        for j in range(count):
            rec = unpack_from('<I12HII', tile, 104+12*nv+36*j)
            m = rec[-1] & 255
            check(3 <= m <= 6, m)
            poly = []
            for h in range(m):
                a, b = vertices[rec[1+h]], vertices[rec[1+(h+1)%m]]
                link = rec[7+h]
                key = None
                if link & 32768:
                    axis = (link & 2) >> 1
                    check(a[axis] == b[axis], (a, b))
                    key = (axis, a[axis])
                    seams[key].update((a, b))
                poly.append((a, b, base+link-1 if link else -1, key))
            polys.append(poly)

    # Split T junctions before pairing reversed spans. Unpaired spans are walls.
    edges, external = [], {}
    for pid, poly in enumerate(polys):
        ring = []
        for a, b, neighbor, key in poly:
            check(a != b, 'zero-length edge')
            if key is None:
                ring.append((a, b, neighbor))
                continue
            points = sorted((v for v in seams[key] if min(a,b) <= v <= max(a,b)), reverse=a>b)
            for u, v in zip(points, points[1:]):
                check((u, v) not in external, 'duplicate seam')
                external[u, v] = pid
                ring.append((u, v, None))
        edges.append(ring)
    edges = [[(a, b, external.get((b,a), -1) if n is None else n) for a,b,n in ring]
             for ring in edges]
    for pid, ring in enumerate(edges):
        for a, b, n in ring:
            check(n == -1 or (n != pid and (b, a, pid) in edges[n]), (pid, n))
            check(all((b[0]-a[0])*(p[1]-a[1]) <= (b[1]-a[1])*(p[0]-a[0])
                      for p, _, _ in ring), ('nonconvex', pid))
    return edges, sum((b,a) in external for a,b in external)//2


def encode(spec, nav, scene, zones, radii):
    key, mid, source, y, np, ng, nt = spec
    rings, seams = polygons(nav, y)
    check(seams == {1902: 83, 1901: 2, 1908: 4, 1: 0}[mid], ('cross-tile portals', seams))
    check((len(rings), len(zones), len(set(g[0] for g in zones))) == (np, ng, nt),
          (key, len(rings), len(zones), set(g[0] for g in zones)))
    verts = sorted({a for ring in rings for a, _, _ in ring})
    ids = {v: i for i, v in enumerate(verts)}
    xs, zs = zip(*verts)
    x0, z0 = min(xs), min(zs)
    cols, rows = (max(xs)-x0)//CELL+1, (max(zs)-z0)//CELL+1
    cells = [[] for _ in range(cols*rows)]
    out = bytearray(pack('<4sHH12s32si6HiiiHH', b'WMAP', 1, mid, key.encode(),
                         sha256(nav).digest(), y, len(verts), np, sum(map(len, rings)),
                         ng, 0, len(radii), x0, z0, CELL, cols, rows))
    for v in verts:
        out += pack('<ii', *v)
    for pid, ring in enumerate(rings):
        out += pack('<B', len(ring))
        xx, zz = [], []
        for a, b, n in ring:
            xx.append((a[0]-x0)//CELL)
            zz.append((a[1]-z0)//CELL)
            dx, dz = b[0]-a[0], b[1]-a[1]
            scale = 10000/math.hypot(dx, dz) if n < 0 else 0
            # Explicit oriented left/right vertex ids, adjacent polygon, outward D4 normal.
            out += pack('<HHhhh', ids[a], ids[b], n, round(-dz*scale), round(dx*scale))
        for r in range(min(zz), max(zz)+1):
            for c in range(min(xx), max(xx)+1):
                cells[r*cols+c].append(pid)
    for cell in cells:
        out += pack('<H', len(cell))
        for pid in cell:
            out += pack('<H', pid)
    for pid, ring in enumerate(rings):
        xx, zz = zip(*(a for a, _, _ in ring))
        xmin, xmax, zmin, zmax = min(xx), max(xx), min(zz), max(zz)
        for i, cell in enumerate(cells):
            x, z = x0+(i % cols)*CELL, z0+(i//cols)*CELL
            overlaps = x <= xmax and x+CELL > xmin and z <= zmax and z+CELL > zmin
            check((pid in cell) == overlaps, ('grid', pid, i))
    for g in zones:
        out += pack('<9i', *g)
    for hero, radius in radii.items():
        out += pack('<Hh', hero, radius)
    checksum = 14695981039346656037
    for byte in out:
        checksum = ((checksum ^ byte)*1099511628211) & 0xffffffffffffffff
    out += pack('<Q', checksum)
    return bytes(out), dict(id=mid, source=source, groundY=y, polygons=np, grass=ng,
                            triggers=nt, doors=0, crossTilePortals=seams, bytes=len(out),
                            fnv64=f'{checksum:016x}', sha256=sha256(out).hexdigest(), navSHA256=sha256(nav).hexdigest(),
                            sceneSHA256=sha256(scene).hexdigest())


def bake(apk):
    radii, capsules = heroes(apk)
    hd = {k.lower(): v for k, v in bundle(apk, 'HDScenes.unity3d').items()}
    files, maps, scanned = {}, {}, []
    for source in ('level12', 'level15', 'level18', 'level20', 'level21', 'moba_HD', 'moba3_HD', 'moba5_HD'):
        sd = source.startswith('level')
        raw = apk.read_data_raw(source) if sd else hd['buildplayer-'+source.lower()]
        sf = SerializedFileV9(source, raw)
        refs, scripts = {}, {}
        for idx, ext in enumerate(sf.externals, 1):
            path = ext['pathName'].lower()
            if path.startswith('library/'):
                continue
            refs[idx] = apk.get_data_sf(path).objects if sd else objects(hd[path])
            for k, (cid, b) in refs[idx].items():
                if cid == 115:
                    scripts[idx, k] = name(b)
        zones = grass(sf.objects, scripts)
        scanned.append(source)
        for spec in MAPS:
            if spec[2] != ('map1' if source == 'level12' else source):
                continue
            [(ref, pid)] = [unpack_from('<ii', b) for cid, b in sf.objects.values() if cid == 196]
            cid, nav = refs[ref][pid]
            check(cid == 194, source)
            key = spec[0]
            files[key+'.wmap'], maps[key] = encode(spec, nav, raw, zones, radii)
    size = sum(map(len, files.values()))
    check(len(files) == 4 and 100*1024 <= size <= 250*1024, size)
    manifest = dict(version=1, apk=APK.name, maps=maps, zeroDoorScenes=scanned,
                    heroRadiusD4=radii, exceptions={'31': 'h_firewizard_pre absent, v19 excluded'})
    files['touch.bin'] = capsules
    files['manifest.json'] = (json.dumps(manifest, indent=2)+'\n').encode()
    return files


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--verify', action='store_true', help='repeat bake and compare existing artifacts')
    args = parser.parse_args()
    apk = ApkUnityArchive(APK)
    try:
        files = bake(apk)
        if args.verify:
            check(files == bake(apk), 'non-reproducible export')
    finally:
        apk.close()
    OUT.mkdir(parents=True, exist_ok=True)
    for key, raw in files.items():
        path = OUT/key
        if args.verify and path.exists():
            check(path.read_bytes() == raw, 'stale '+key+' (regenerate without --verify)')
        else:
            path.write_bytes(raw)
        print(key, len(raw), sha256(raw).hexdigest())
    print('WMAP total bytes', sum(len(b) for k, b in files.items() if k.endswith('.wmap')))
    print('PASS geometry, adjacency, grid, grass, 101 hero records, 8 zero-door scenes',
          'and byte reproducibility' if args.verify else '')


if __name__ == '__main__':
    main()
