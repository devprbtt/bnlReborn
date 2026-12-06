"""Independent rule checks for Maps/map_sr2_tidebreak.bnlbin (read-only).

Run from the server repository root:  python tools/validate_tidebreak_map.py [--json out.json]

Checks the conventions shared by the most-played 3-cube maps plus the engine
rules the payload must satisfy: exact mirror symmetry, objective set and
placement, metal foundations, clear objective volumes, enclosed locked spawn
rooms with team-owned force-field doors, stability of every block, and walking
routes for each team from spawn to every objective and drop point and back.
"""
import argparse
from collections import deque
import json
from pathlib import Path
import sys
import zlib
import base64

import numpy as np

MAP = Path('Maps/map_sr2_tidebreak.bnlbin')
METAL, FORCE_FIELD, LOCKED = 10, 44, 59
MIRROR_BITS = [1, 0, 4, 6, 2, 7, 3, 5]
CORNERS = [(0, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 1), (1, 1, 0), (0, 1, 1), (1, 0, 1), (1, 1, 1)]
OBJECTIVES = {'unit_base_shield_rush': 4, 'unit_shield_line_2_to_base': 2, 'unit_shield_line_1_to_2': 2}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--cards', required=True, help='catalogue dump (list of cards) for block properties')
    parser.add_argument('--json', help='write the report here')
    parser.add_argument('--map', default=str(MAP), help='payload to check')
    args = parser.parse_args()
    cards = json.load(open(args.cards, encoding='utf-8'))
    blocks = {c['block_id']: c for c in cards if c.get('category') == 'block'}

    doc = json.loads(zlib.decompress(Path(args.map).read_bytes()))
    m = doc['map']
    X, Y, Z = (m['size'][a] for a in 'xyz')
    raw = np.frombuffer(zlib.decompress(base64.b64decode(m['blocks_data'])), np.uint8)
    assert raw.size == X * Y * Z * 4, 'expected the 4-byte cell format'
    cells = raw.reshape(X, Y, Z, 4)
    ids, vdata, ldata = cells[..., 0].astype(int), cells[..., 2], cells[..., 3]
    colors = zlib.decompress(base64.b64decode(m['colors_data']))
    assert len(colors) == X * Y * Z
    unknown = set(np.unique(ids).tolist()) - set(blocks)
    assert not unknown, f'unknown block ids {unknown}'
    report = {'map_id': doc['map_id'], 'size': [X, Y, Z], 'checks': {}}
    checks = report['checks']

    def ok(name, cond, detail=''):
        checks[name] = {'pass': bool(cond), 'detail': detail}
        print(('PASS ' if cond else 'FAIL ') + name + (f'  ({detail})' if detail else ''))

    # ---- symmetry ---------------------------------------------------------
    flip = ids[::-1]
    ok('mirror_ids', (ids == flip).all())
    swapped = np.where(ldata[::-1] == 1, 2, np.where(ldata[::-1] == 2, 1, ldata[::-1]))
    ok('mirror_force_field_teams', (ldata == swapped).all())
    remap = np.zeros_like(vdata)
    for bit, to in enumerate(MIRROR_BITS):
        remap |= ((vdata[::-1] >> bit) & 1) << to
    ok('mirror_slopes', (vdata == remap).all())

    # ---- objectives -------------------------------------------------------
    units = m['units']
    objs = [u for u in units if u['unit_key'] in OBJECTIVES]
    per_team = {t: sorted(u['unit_key'] for u in objs if u['team'] == t) for t in ('team1', 'team2')}
    ok('three_objectives_per_team', per_team['team1'] == per_team['team2'] == sorted(OBJECTIVES), str(per_team))
    mirrored = True
    for u in objs:
        if u['team'] != 'team1':
            continue
        s = OBJECTIVES[u['unit_key']]
        twin = [v for v in objs if v['team'] == 'team2' and v['unit_key'] == u['unit_key']][0]
        p, q = u['position'], twin['position']
        mirrored &= (q['x'] == X - s - p['x'] and q['y'] == p['y'] and q['z'] == p['z'])
    ok('objectives_mirrored', mirrored)
    centre = X / 2
    dist = {u['unit_key']: round(centre - (u['position']['x'] + OBJECTIVES[u['unit_key']] / 2), 1)
            for u in objs if u['team'] == 'team1'}
    report['objective_distance_from_centre'] = dist
    ok('objective_spacing_matches_references',
       24 <= dist['unit_shield_line_1_to_2'] <= 40 and 36 <= dist['unit_shield_line_2_to_base'] <= 75
       and 74 <= dist['unit_base_shield_rush'] <= 115
       and dist['unit_shield_line_1_to_2'] < dist['unit_shield_line_2_to_base'] < dist['unit_base_shield_rush'],
       str(dist))
    props = m['properties']
    ok('objectives_behind_build_barrier',
       all(u['position']['x'] + OBJECTIVES[u['unit_key']] <= props['barrier_1_team_1'] for u in objs if u['team'] == 'team1'))

    found_ok, clear_ok = True, True
    for u in objs:
        s = OBJECTIVES[u['unit_key']]
        x, y, z = (int(u['position'][a]) for a in 'xyz')
        found_ok &= bool((ids[x:x + s, y - 1, z:z + s] == METAL).all())
        clear_ok &= bool((ids[x:x + s, y:y + s + 2, z:z + s] == 0).all())
    ok('metal_foundation_under_every_objective', found_ok)
    ok('objective_volume_and_headroom_clear', clear_ok)

    # ---- spawn rooms -------------------------------------------------------
    team_bits = {'team1': 1, 'team2': 2}
    for sp in m['spawn_points']:
        seed = tuple(int(sp['position'][a]) for a in 'xyz')
        seen, q, walls, leak = {seed}, deque([seed]), {}, False
        while q:
            p = q.popleft()
            for d in ((1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)):
                n = (p[0] + d[0], p[1] + d[1], p[2] + d[2])
                if not all(0 <= n[i] < (X, Y, Z)[i] for i in range(3)):
                    leak = True
                    continue
                if n in seen:
                    continue
                b = ids[n]
                if b in (0, LOCKED):
                    seen.add(n)
                    q.append(n)
                    if len(seen) > 2000:
                        leak = True
                        q.clear()
                        break
                else:
                    walls[b] = walls.get(b, 0) + 1
        locked = all(ids[p] == LOCKED for p in seen)
        doors = np.argwhere(ids == FORCE_FIELD)
        own = [tuple(d) for d in doors if abs(d[0] - seed[0]) < 12 and abs(d[2] - seed[2]) < 12]
        door_team = all(ldata[d] & 3 == team_bits[sp['team']] for d in own)
        ok(f"spawn_room_{sp['team']}",
           not leak and 150 <= len(seen) <= 300 and locked and set(walls) <= {METAL, FORCE_FIELD}
           and door_team and len(own) >= 12,
           f'volume {len(seen)}, all locked {locked}, walls {walls}, doors {len(own)} owned {door_team}')

    # ---- stability ---------------------------------------------------------
    solid = (ids != 0) & (ids != LOCKED)
    floatable = np.isin(ids, [METAL, FORCE_FIELD] + [k for k, c in blocks.items() if c.get('can_stay_in_air')])
    plane = int(props['plane_position'])
    grounded = np.isin(ids, [k for k, c in blocks.items() if c.get('grounded')])
    slope = np.isin(ids, [k for k, c in blocks.items() if c['visual']['type'] == 'slope'])
    stable = np.zeros_like(solid)
    q = deque()
    for p in map(tuple, np.argwhere(solid & (floatable | (np.arange(Y)[None, :, None] == plane)))):
        stable[p] = True
        q.append(p)
    below = solid & (np.arange(Y)[None, :, None] < plane)   # stable but not propagating

    def face_ok(p, d):
        """Can block p be supported through its face pointing along d (toward the supporter)?"""
        if grounded[p] and d != (0, -1, 0):
            return False
        if slope[p] and vdata[p]:
            axis = [i for i in range(3) if d[i]][0]
            side = 1 if d[axis] > 0 else 0
            present = sum(1 for i, c in enumerate(CORNERS) if c[axis] == side and not (vdata[p] >> i) & 1)
            return present >= 3
        return True

    while q:
        p = q.popleft()
        for d in ((1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)):
            n = (p[0] + d[0], p[1] + d[1], p[2] + d[2])
            if not all(0 <= n[i] < (X, Y, Z)[i] for i in range(3)) or stable[n] or not solid[n]:
                continue
            if face_ok(n, (-d[0], -d[1], -d[2])):
                stable[n] = True
                q.append(n)
    unstable = solid & ~stable & ~below
    ok('every_block_stable', unstable.sum() == 0, f'{int(unstable.sum())} unstable of {int(solid.sum())}')

    # ---- walking routes ------------------------------------------------------
    solid_support = np.isin(ids, [k for k, c in blocks.items() if c['solid']]) & (ids != FORCE_FIELD)

    def passable(team):
        bit = team_bits[team]
        free = np.isin(ids, [k for k, c in blocks.items() if not c['solid'] and c['passable'] == 'any'])
        return free | ((ids == FORCE_FIELD) & ((ldata & 3) == bit))

    def standable(team):
        pas = passable(team)
        st = np.zeros_like(pas)
        st[:, 1:Y - 1, :] = pas[:, 1:Y - 1, :] & pas[:, 2:, :] & solid_support[:, :Y - 2, :]
        st[:, :plane + 1, :] = False          # in the water / below the kill line
        return st

    def bfs(team, starts, reverse=False):
        st = standable(team)
        pas = passable(team)
        seen = set(s for s in starts if st[s])
        q = deque(seen)
        while q:
            x, y, z = q.popleft()
            for dx, dz in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                nx, nz = x + dx, z + dz
                if not (0 <= nx < X and 0 <= nz < Z):
                    continue
                for ny in range(max(1, y - 4), min(Y - 1, y + 2)):
                    up = ny - y if not reverse else y - ny
                    if up > 1 or up < -4 or not st[nx, ny, nz] or (nx, ny, nz) in seen:
                        continue
                    # Stepping up needs headroom for the jump arc on the lower cell.
                    low_x, low_y, low_z = (x, y, z) if ny > y else (nx, ny, nz)
                    if ny != y and low_y + 2 < Y and not pas[low_x, low_y + 2, low_z]:
                        continue
                    seen.add((nx, ny, nz))
                    q.append((nx, ny, nz))
        return seen

    def near(unit_pos, size, seen, r=2):
        x, y, z = (int(unit_pos[a]) for a in 'xyz')
        return any((xx, yy, zz) in seen for xx in range(x - r, x + size + r) for zz in range(z - r, z + size + r)
                   for yy in range(y - 2, y + size + 1))

    routes = {}
    for sp in m['spawn_points']:
        team = sp['team']
        start = tuple(int(sp['position'][a]) for a in 'xyz')
        fwd = bfs(team, [start])
        targets = {}
        for u in units:
            size = OBJECTIVES.get(u['unit_key'], 1)
            label = f"{u['unit_key']}:{u.get('team')}@{u['position']['x']},{u['position']['z']}"
            reach = near(u['position'], size, fwd)
            back = False
            if reach:
                x, y, z = (int(u['position'][a]) for a in 'xyz')
                ring = [p for p in fwd if x - 2 <= p[0] < x + size + 2 and z - 2 <= p[2] < z + size + 2]
                back = start in bfs(team, ring[:50])
            targets[label] = {'reachable': reach, 'can_return_to_spawn': back}
        routes[team] = {'standable_cells_reached': len(fwd), 'targets': targets}
        good = all(t['reachable'] and t['can_return_to_spawn'] for t in targets.values())
        ok(f'routes_{team}', good, ', '.join(k for k, t in targets.items() if not (t['reachable'] and t['can_return_to_spawn'])))
    report['routes'] = routes

    drops = [u for u in units if 'drop_point' in u['unit_key']]
    on_ground = all(solid_support[int(u['position']['x']), int(u['position']['y']) - 1, int(u['position']['z'])]
                    and ids[int(u['position']['x']), int(u['position']['y']), int(u['position']['z'])] == 0 for u in drops)
    ok('drop_points_on_centre_line_and_ground',
       on_ground and all(u['position']['x'] == centre and u.get('team') == 'neutral' for u in drops)
       and sum('blockbuster' in u['unit_key'] for u in drops) == 3, f'{len(drops)} drops')

    # ---- no open sightline between the spawn doors ------------------------
    opaque = solid_support | (ids == FORCE_FIELD)

    def blocked(a, b):
        a, b = np.array(a, float), np.array(b, float)
        n = int(np.linalg.norm(b - a) * 4)
        for t in np.linspace(0, 1, n)[1:-1]:
            x, y, z = (a + (b - a) * t).astype(int)
            if opaque[x, y, z]:
                return True
        return False

    spawns = {sp['team']: sp['position'] for sp in m['spawn_points']}
    open_lines = []
    for dz in (-1.5, 0, 1.5):
        for ey in (1.6, 2.2, 2.8):          # standing eye height up to a jump inside the 3-high door
            a = (spawns['team1']['x'] + 6.5, spawns['team1']['y'] + ey, spawns['team1']['z'] + dz)
            for dz2 in (-1.5, 0, 1.5):
                b = (spawns['team2']['x'] - 6.5, spawns['team2']['y'] + ey, spawns['team2']['z'] + dz2)
                if not blocked(a, b):
                    open_lines.append((a, b))
    ok('no_spawn_door_to_spawn_door_sightline', not open_lines, f'{len(open_lines)} open of 27: {open_lines[:3]}')

    report['all_pass'] = all(c['pass'] for c in checks.values())
    if args.json:
        Path(args.json).write_text(json.dumps(report, indent=2) + '\n')
    print('ALL PASS' if report['all_pass'] else 'SOME CHECKS FAILED')
    sys.exit(0 if report['all_pass'] else 1)


if __name__ == '__main__':
    main()
