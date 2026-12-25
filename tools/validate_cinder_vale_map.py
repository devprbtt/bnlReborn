"""Independent rule checks for Maps/map_sr2_cinder_vale.bnlbin (read-only).

    python tools/validate_cinder_vale_map.py --cards <catalogue.json> [--json out.json] [--map payload]

Reads the payload only (never the generator) and checks the engine rules every map
must satisfy plus the design brief: granite bed, lava kill plane, dirt over stone,
objective heights, spacing and exposure, three equal lanes, the Blockbuster pads, white-brick
floors, the tall structures of the middle and the range of walkable heights.
"""
import argparse
import base64
from collections import deque
import json
from pathlib import Path
import sys
import zlib

import numpy as np

DIRT, STONE, LAVA, METAL, FIELD, GRANITE, LOCKED, WHITE = 1, 3, 4, 10, 44, 46, 59, 66
MIRROR_BITS = [1, 0, 4, 6, 2, 7, 3, 5]
CORNERS = [(0, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 1), (1, 1, 0), (0, 1, 1), (1, 0, 1), (1, 1, 1)]
SIZES = {'unit_base_shield_rush': 4, 'unit_shield_line_1_to_base': 2}
FACES = ((1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--cards', required=True)
    parser.add_argument('--json')
    parser.add_argument('--map', default='Maps/map_sr2_cinder_vale.bnlbin')
    args = parser.parse_args()
    blocks = {c['block_id']: c for c in json.load(open(args.cards, encoding='utf-8')) if c.get('category') == 'block'}
    doc = json.loads(zlib.decompress(Path(args.map).read_bytes()))
    m, props = doc['map'], doc['map']['properties']
    X, Y, Z = dims = tuple(m['size'][a] for a in 'xyz')
    cells = np.frombuffer(zlib.decompress(base64.b64decode(m['blocks_data'])), np.uint8).reshape(X, Y, Z, 4)
    ids, vdata, ldata = cells[..., 0].astype(int), cells[..., 2], cells[..., 3]
    assert len(zlib.decompress(base64.b64decode(m['colors_data']))) == X * Y * Z
    assert set(np.unique(ids).tolist()) <= set(blocks), 'unknown block id'
    report = {'map_id': doc['map_id'], 'size': dims, 'checks': {}, 'measured': {}}
    checks, measured = report['checks'], report['measured']

    def ok(name, cond, detail=''):
        checks[name] = {'pass': bool(cond), 'detail': str(detail)}
        print(('PASS ' if cond else 'FAIL ') + name + (f'  ({detail})' if detail != '' else ''))

    def of(test):
        return np.isin(ids, [k for k, c in blocks.items() if test(c)])

    def inside(p):
        return all(0 <= p[i] < dims[i] for i in range(3))

    # ---- symmetry -------------------------------------------------------------
    sloped = of(lambda c: c['visual']['type'] == 'slope')
    ok('mirror_blocks', (ids == ids[::-1]).all())
    l = ldata[::-1]
    ok('mirror_teams', (ldata == np.where(l == 1, 2, np.where(l == 2, 1, l))).all())
    flipped = np.zeros_like(vdata)
    for bit, to in enumerate(MIRROR_BITS):
        flipped |= ((vdata[::-1] >> bit) & 1) << to
    ok('mirror_slopes', (np.where(sloped, vdata == flipped, vdata == vdata[::-1])).all())

    # ---- objectives -------------------------------------------------------------
    units = m['units']
    objective = {(u['unit_key'], u['team']): tuple(int(u['position'][a]) for a in 'xyz') for u in units if u['unit_key'] in SIZES}
    ok('two_objectives_per_team', len(objective) == 4 == sum(u['unit_key'] in SIZES for u in units), sorted(objective))
    base, cube = (objective[k, 'team1'] for k in SIZES)
    ok('objectives_mirrored', all(objective[k, 'team2'] == (X - s - objective[k, 'team1'][0],) + objective[k, 'team1'][1:]
                                  for k, s in SIZES.items()))
    gap = [abs(objective['unit_base_shield_rush', t][0] + 2 - objective['unit_shield_line_1_to_base', t][0] - 1) for t in ('team1', 'team2')]
    ok('objective_distance_doubled', gap == [62, 62], f'{gap} columns between centres; the first version had 31')
    metal = headroom = True
    for (key, _), (x, y, z) in objective.items():
        s = SIZES[key]
        metal &= bool((ids[x:x + s, y - 1, z:z + s] == METAL).all())
        headroom &= bool((ids[x - 1:x + s + 1, y:y + s + 3, z - 1:z + s + 1] == 0).all())
    ok('metal_under_every_objective', metal)
    ok('objective_volume_clear', headroom)
    ok('objectives_behind_build_barrier', cube[0] + 2 < props['barrier_1_team_1'] < X / 2 < props['barrier_1_team_2'])

    # ---- lava, granite bed, dirt over stone -----------------------------------------
    ok('lava_kill_plane', props['plane'] == 'LavaPlane' and props['kill_position'] == props['plane_position'] and
       props['kill_position'] == 1.0, f"plane {props['plane_position']}, kill {props['kill_position']}")
    bed = (ids[:, :3] == GRANITE).all(axis=1)
    ground_low = (ids[:, 3:5] != 0).any(axis=1)        # anything standing in or just above the lava
    earth = np.isin(ids, (DIRT, LAVA)).any(axis=1)
    ok('granite_bed_three_high', not (ids[:, :3] != 0).any(axis=1)[~bed].any() and bed[ground_low | earth].all(),
       f'{int(bed.sum())} columns, {int((earth & ~bed).sum())} terrain columns without it')
    exposed_granite = np.arange(3)[(ids[:, :3][np.broadcast_to(bed[:, None], (X, 3, Z))] == GRANITE).reshape(-1, 3).all(0)] + 1 - props['plane_position']
    ok('granite_two_blocks_above_the_lava', exposed_granite.max() == 2 and not (ids == LAVA).any(), f'granite top is {exposed_granite.max()} above the lava')
    above = np.concatenate([ids[:, 1:], np.zeros((X, 1, Z), int)], 1)
    below = np.concatenate([np.zeros((X, 1, Z), int), ids[:, :-1]], 1)
    natural = np.zeros((X, Z), bool)                 # columns holding only granite, stone and one dirt cap (plus plants)
    plants = of(lambda c: not c['solid'] and c['block_id'] not in (0, LAVA, LOCKED))
    capped = 0
    for x in range(X):
        for z in range(Z):
            c = ids[x, :, z][(ids[x, :, z] != 0) & ~plants[x, :, z]]
            if len(c) and c[-1] == DIRT and (c[:-1][3:] == STONE).all() and (c[:-1] != DIRT).all():
                natural[x, z] = True
    dirt = ids == DIRT
    capped = int((dirt & np.isin(below, (STONE, METAL))).sum())
    buried = 0                                       # a second dirt block lower in the same unbroken column
    for x, z in np.argwhere(dirt.sum(1) > 1):
        ys_ = np.nonzero(dirt[x, :, z])[0]
        buried += sum((ids[x, a:b, z] != 0).all() for a, b in zip(ys_, ys_[1:]))
    ok('dirt_is_one_layer_on_stone', capped == int(dirt.sum()) and not buried, f'{capped} of {int(dirt.sum())} dirt blocks; '
       f'{int(natural.sum())} pure terrain columns')

    # ---- Blockbuster pads -------------------------------------------------------------
    drops = [u for u in units if u['unit_key'] == 'unit_special_drop_point_blockbuster']
    pads = sorted(tuple(int(np.floor(u['position'][a])) for a in 'xyz') for u in drops)
    ok('three_pads_on_centre_line', len(pads) == 3 and all(u['position']['x'] == X / 2 and u['team'] == 'neutral' for u in drops), pads)
    exact = all((ids[x - 1:x + 2, y - 1, z - 1:z + 2] == METAL).all()
                and (ids[x - 3:x + 4, y - 1, z - 3:z + 4] == METAL).sum() == 9
                and (u['position']['z'] % 1 == 0.5) for (x, y, z), u in zip(pads, drops))
    ok('pad_is_exactly_3x3_metal_centred_on_the_drop', exact)
    ok('pads_open_to_the_sky', all(not ids[x - 3:x + 4, y:, z - 3:z + 4].any() or
                                  plants[x - 3:x + 4, y:, z - 3:z + 4].sum() == (ids[x - 3:x + 4, y:, z - 3:z + 4] != 0).sum()
                                  for x, y, z in pads))
    ground = {'cube': cube[1], 'base': base[1], 'pads': sorted({p[1] for p in pads})}
    ok('mid_same_height_as_first_objective_base_higher', ground['pads'] == [cube[1]] and base[1] >= cube[1] + 6, ground)

    # ---- spawn rooms --------------------------------------------------------------------
    for sp in m['spawn_points']:
        seed = tuple(int(sp['position'][a]) for a in 'xyz')
        seen, q, walls = {seed}, deque([seed]), set()
        while q and len(seen) < 2000:
            p = q.popleft()
            for d in FACES:
                n = tuple(p[i] + d[i] for i in range(3))
                if n in seen or not inside(n):
                    continue
                if ids[n] in (0, LOCKED):
                    seen.add(n)
                    q.append(n)
                else:
                    walls.add(int(ids[n]))
        doors = [tuple(d) for d in np.argwhere(ids == FIELD) if abs(d[0] - seed[0]) < 12]
        ok(f"spawn_room_{sp['team']}", 150 <= len(seen) <= 300 and all(ids[p] == LOCKED for p in seen)
           and walls == {METAL, FIELD} and len(doors) >= 12 and all(ldata[d] == int(sp['team'][-1]) for d in doors),
           f'{len(seen)} no-build cells, {len(doors)} force-field cells')

    # ---- stability (same rule as MapBinary.InitStabilityData) ----------------------------------
    solid = (ids != 0) & (ids != LOCKED)
    plane = int(props['plane_position'])
    ys = np.arange(Y)[None, :, None]
    grounded = of(lambda c: c.get('grounded'))
    stable = solid & (of(lambda c: c.get('can_stay_in_air')) | (ys == plane))
    q = deque(map(tuple, np.argwhere(stable)))
    while q:
        p = q.popleft()
        for d in FACES:
            n = (p[0] + d[0], p[1] + d[1], p[2] + d[2])
            if not inside(n) or stable[n] or not solid[n] or (grounded[n] and d != (0, 1, 0)):
                continue
            if sloped[n] and vdata[n]:
                axis = next(i for i in range(3) if d[i])
                side = 0 if d[axis] > 0 else 1
                if sum(c[axis] == side and not (vdata[n] >> i) & 1 for i, c in enumerate(CORNERS)) < 3:
                    continue
            stable[n] = True
            q.append(n)
    loose = np.argwhere(solid & ~stable & (ys >= plane))
    ok('every_block_stable', len(loose) == 0, f'{len(loose)} loose of {int(solid.sum())} {loose[:8].tolist()}')

    # ---- walking ----------------------------------------------------------------------------------
    support = of(lambda c: c['solid']) & (ids != FIELD)
    free = of(lambda c: not c['solid'] and c['passable'] == 'any') & (ids != LAVA)

    def walker(team, walls=()):
        pas = free | ((ids == FIELD) & (ldata == team))
        for s in walls:
            pas = pas.copy()
            pas[s] = False
        stand = np.zeros_like(pas)
        stand[:, 1:-1] = pas[:, 1:-1] & pas[:, 2:] & support[:, :-2]
        stand[:, :plane + 1] = False
        return pas, stand

    def distances(model, starts, reverse=False):
        pas, stand = model
        dist = {s: 0 for s in starts if stand[s]}
        q = deque(dist)
        while q:
            x, y, z = p = q.popleft()
            for dx, dz in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                nx, nz = x + dx, z + dz
                if not (0 <= nx < X and 0 <= nz < Z):
                    continue
                for ny in range(max(1, y - 4), min(Y - 2, y + 4) + 1):
                    up = y - ny if reverse else ny - y
                    if not -4 <= up <= 1 or not stand[nx, ny, nz] or (nx, ny, nz) in dist:
                        continue
                    low, high = ((x, y, z), ny) if ny > y else ((nx, ny, nz), y)      # headroom at the step
                    if not pas[low[0], low[1]:high + 2, low[2]].all():
                        continue
                    dist[nx, ny, nz] = dist[p] + 1
                    q.append((nx, ny, nz))
        return dist

    def ring(p, s):
        x, y, z = p
        return [(a, b, c) for a in range(x - 1, x + s + 1) for c in range(z - 1, z + s + 1) for b in range(y - 1, y + 2)]

    lengths = {}
    for sp in m['spawn_points']:
        team = int(sp['team'][-1])
        model, start = walker(team), tuple(int(sp['position'][a]) for a in 'xyz')
        fwd, back = distances(model, [start]), distances(model, [start], reverse=True)
        bad = []
        for u in units:
            p = tuple(int(np.floor(u['position'][a])) for a in 'xyz')
            cellsnear = ring(p, SIZES.get(u['unit_key'], 1))
            out = [fwd[c] for c in cellsnear if c in fwd]
            home = [back[c] for c in cellsnear if c in back]
            if not out or not home:
                bad.append((u['unit_key'], p))
            else:
                lengths[f"team{team} -> {u['unit_key'][5:]}@{p[0]},{p[2]}"] = min(out)
        ok(f'routes_out_and_back_team{team}', not bad, bad)
    measured['walk_from_spawn'] = lengths

    # ---- equal lanes ------------------------------------------------------------------------------------
    model = walker(1)
    lane = {}
    for x, y, z in pads:
        dist = distances(model, [(x, y, z)], reverse=True)
        lane[z] = {'bridge_to_pad': dist.get((97, y, z)), 'cube_terrace_to_pad': min(v for (a, b, c), v in dist.items() if a == 93 and b == y),
                   'valley_floor_to_pad': min((v for (a, b, c), v in dist.items() if a == 105 and b <= 10), default=None),
                   'mirror_side': dist.get((X - 1 - 97, y, z))}
    measured['lane_walks'] = lane
    ok('same_approach_length_to_every_pad', len({(v['bridge_to_pad'], v['cube_terrace_to_pad'], v['mirror_side']) for v in lane.values()}) == 1
       and max(v['valley_floor_to_pad'] for v in lane.values()) - min(v['valley_floor_to_pad'] for v in lane.values()) <= 2
       and all(v['bridge_to_pad'] == v['mirror_side'] for v in lane.values()), lane)
    profile = [np.where(support[93:X - 93, 17:22, z - 6:z + 7], 1, 0) for _, _, z in pads]
    diff = max(int(np.abs(profile[0] - p)[22:-22].sum()) for p in profile)      # between the gate pillars
    ok('same_cover_layout_around_every_pad', diff <= 12, f'{diff} differing cells between lanes')

    # ---- sight ---------------------------------------------------------------------------------------------
    opaque = support | (ids == FIELD)

    def clear(a, b):
        a, b = np.array(a, float), np.array(b, float)
        n = int(np.linalg.norm(b - a) * 5)
        pts = (a + (b - a) * np.linspace(0, 1, n)[1:-1, None]).astype(int)
        return not opaque[tuple(pts.T)].any()

    seen = {}
    for x, y, z in pads:
        target = (x + 0.5, y + 0.6, z + 0.5)
        for side, sx in (('team1', 97.5), ('team2', X - 97.5)):
            eyes = [(sx, y + 1.6, z + 0.5 + dz) for dz in np.arange(-3, 3.1, 0.5)]
            seen[f'{side}@{z}'] = sum(clear(e, target) for e in eyes) / len(eyes)
    measured['pad_visible_from_bridge_ends'] = seen
    ok('pads_visible_from_both_sides', min(seen.values()) == 1, seen)
    eyes = [(x + 0.5, y + 1.6, z + 0.5) for x, y, z in np.argwhere(model[1]) if 115 <= x <= 131 and 16 < y < 20 and (x + z) % 3 == 0]

    def exposure(p, s):
        marks = [(p[0] + s / 2, p[1] + f * s, p[2] + s / 2) for f in (0.5, 0.95)]
        shell = [(p[0] + s + 0.1, t[1], t[2]) for t in marks]
        return sum(any(clear(e, t) for t in shell) for e in eyes) / len(eyes)
    exposed = {'cube': round(exposure(cube, 2), 3), 'base': round(exposure(base, 4), 3)}
    measured['objective_exposure_from_mid'] = exposed
    ok('cube_lightly_covered_base_fortified', exposed['cube'] > 0.05 and exposed['base'] == 0, exposed)
    around = {k: int(support[p[0] - 10:p[0] + 17, p[1]:p[1] + 6, max(0, p[2] - 25):p[2] + 27].sum()) for k, p in (('cube', cube), ('base', base))}
    measured['solid_blocks_near'] = around
    a = [(sp['position']['x'], sp['position']['y'] + 1.6, sp['position']['z']) for sp in m['spawn_points']]
    ok('no_spawn_to_spawn_sightline', not any(clear((a[0][0] + 6, a[0][1] + dy, a[0][2] + d), (a[1][0] - 6, a[1][1] + dy, a[1][2] + e))
                                             for d in (-1, 0, 1) for e in (-1, 0, 1) for dy in (0, 1)))

    # ---- keep: three separate ways in; vantage points reachable by the owning side --------------------------------
    y0, y1 = base[1], base[1] + 20
    gates = {'front': np.s_[34:39, y0:y1, 54:67], 'south': np.s_[20:29, y0:y1, 33:37], 'north': np.s_[20:29, y0:y1, 84:88]}
    ways = {}
    for name in gates:
        shut = [s for other, s in gates.items() if other != name]
        d = distances(walker(2, shut), [pads[1]])
        ways[name] = min((d[c] for c in ring(base, 4) if c in d), default=None)
    measured['enemy_walk_centre_pad_to_base_by_gate'] = ways
    ok('three_independent_ways_into_the_keep', all(ways.values()), ways)
    d = distances(model, [tuple(int(m['spawn_points'][0]['position'][k]) for k in 'xyz')])
    vantage = {n: (p in d) for n, p in {'ridge deck': (129, 29, 41), 'roof deck': (129, 29, 79), 'keep wall': (36, 38, 48),
                                       'house first floor': (123, 21, 79), 'house second floor': (123, 25, 79),
                                       'bell tower': (123, 40, 76), 'south beacon': (121, 35, 9), 'north beacon': (121, 35, 111),
                                       'south turret': (54, 30, 48), 'north turret': (54, 30, 72),
                                       'south lookout': (87, 26, 41), 'north lookout': (87, 26, 79)}.items()}
    ok('vantage_points_reachable', all(vantage.values()), vantage)

    # ---- requested character: height changes, tall middle, white floors ------------------------------------------
    walk = {'keep': (15, 36), 'bailey and gorge': (38, 69), 'terrace': (70, 95), 'valley': (96, 113), 'middle': (114, X // 2)}
    levels = {}                                      # 5th and 95th percentile of the walkable ground, so edges do not count
    for n, (lo, hi) in walk.items():
        ground_y = [b - 1 for (a, b, c) in d if lo <= a <= hi] or [0]
        levels[n] = [int(np.percentile(ground_y, q)) for q in (5, 95)]
    measured['walkable_ground_height_by_area'] = levels
    ok('height_changes_in_every_area', all(b - a >= 5 for a, b in levels.values())
       and max(b for _, b in levels.values()) - min(a for a, _ in levels.values()) >= 20, levels)
    height = np.where(support.any(1), Y - 1 - np.argmax(support[:, ::-1], axis=1), -1)
    middle = height[114:X // 2 + 1]
    tall = {'south beacon': int(middle[:, :15].max()), 'ridge': int(middle[:, 30:52].max()), 'bell tower': int(middle[:, 68:90].max()),
            'north beacon': int(middle[:, 106:].max())}
    measured['tallest_solid_block_in_the_middle'] = tall
    ok('tall_structures_in_the_middle', min(tall.values()) >= 34 and tall['bell tower'] >= 44 and tall['ridge'] >= 38, tall)
    face = np.where(height >= 0, np.take_along_axis(ids, np.maximum(height, 0)[:, None], 1)[:, 0], 0)
    land = height >= 0
    share = {n: round(float((face == b)[land].mean()), 3) for n, b in (('dirt', DIRT), ('stone', STONE), ('white_brick', WHITE))}
    measured['top_surface_share'] = share
    court = np.array([ids[x, base[1] - 1, z] for x in range(15, 34) for z in range(36, 85)])
    ok('white_brick_floors', (court == WHITE).mean() > 0.5 and (ids[95:116, 16, 57:64] == WHITE).all()
       and (ids[cube[0] - 3:cube[0] + 5, 16, cube[2] - 3:cube[2] + 5] == WHITE).mean() > 0.4,
       f'courtyard {(court == WHITE).mean():.0%} white; surface shares {share}')

    report['all_pass'] = all(c['pass'] for c in checks.values())
    if args.json:
        Path(args.json).write_text(json.dumps(report, indent=2, default=str) + '\n', encoding='utf-8', newline='\n')
    print(json.dumps(measured, indent=1))
    print('ALL PASS' if report['all_pass'] else 'SOME CHECKS FAILED')
    sys.exit(0 if report['all_pass'] else 1)


if __name__ == '__main__':
    main()
