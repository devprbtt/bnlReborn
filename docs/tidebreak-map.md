# Tidebreak — new 3-cube map (2026-12-06)

Status: payload, CDB card and validation prepared on
`feature/map-tidebreak-20261206`. **Not deployed, not in any pool, not playtested.**

Player-facing note (for the release that adds it to a pool):
New map: Tidebreak. Two harbour forts face off across a tidal channel. Push
the central causeway or flank over the reef bridges. Two Cubes and a Base.

## Reference data

Built to the measured conventions of the 3-cube maps players actually choose. These are
the Casual match counts for 3-cube maps from the live archive (`playerData.db`, `Matches`
table, read-only; archive spans 19 Aug–5 Dec 2026):

| Map | Matches | Avg length |
| --- | ---: | ---: |
| Wilson's Bay Mid Edit | 31 | 34 min |
| Olympia Ivy Edit | 30 | 27 min |
| Beach Base Mid Edit - Conquest | 26 | 22 min |
| Stone Temple Mid Edit | 25 | 30 min |
| Mountain Express | 25 | 28 min |
| Sky Bridge Don Edit - Conquest | 24 | 24 min |
| Mountain Express Mid Edit | 23 | 29 min |
| Blockageddon 3 Cube | 21 | 30 min |
| Shuko Style | 19 | 29 min |

Measured from those payloads (distances from the centre plane, to the objective centre):

| Convention | References | Tidebreak |
| --- | --- | --- |
| Size (X×Y×Z) | 252–288 × 40–60 × 88–140 | 256 × 48 × 104 |
| Symmetry | mirror across X centre (Wilson's: point) | exact mirror |
| Front cube (`line_1_to_2`) | 27–36 | 32 |
| Second cube (`line_2_to_base`) | 37–74, usually the other lane | 53, opposite lane |
| Base | 74–114, own island + bridge | 104, own island + bridge |
| Build barrier 1 | centre ± 13.5–18.5 | centre ± 14.5 |
| Spawn room | 183–272 cells, metal shell, force-field doors, all `block_air_locked` | 240 cells, 4 doors (48 force-field cells) |
| Objective foundation | metal under every cube; metal rim around the base | same |
| Drops on centre line | 3 Blockbuster + 2–3 resource | 3 + 2 |
| Liquid | water/lava plane 0.5–7.5, kill 0.5–4.5 | water 2.5, kill 1.5 |

## Layout

Team 1 at low X; team 2 is the exact mirror (`x → 255 − x`, force-field team bits
swapped, slope corner bits remapped).

- **Base island** (west): base cube on a plateau (y 15) in a 6×6 metal pad with a metal
  rim, brick parapet facing the enemy with two stone watch posts, ramp to a wooden bridge.
- **Spawn** at the island end of the bridge, 72 blocks from the centre: four team doors
  (base bridge, causeway, north lane, south lane). A brick blast wall and crates outside
  the east door break the long causeway sightline into the spawn.
- **Second cube**: north hill (y 16), next to a terraced stone lookout that overlooks it
  and the north reef bridge.
- **Front cube**: south outcrop (y 13), with a crenellated brick wall toward the enemy and
  a low sea wall, guarding the landing of the south reef bridge.
- **Centre**: plaza isle (y 9) with a pillared stone frame over the central Blockbuster
  drop, sandbag cover, two resource drops; the causeway road joins both spawns' east exits.
  Flanks: north reef bridge (deck y 10) and south reef bridge (deck y 9), each with a
  Blockbuster drop at the centre line.
- Concrete paths mark spawn → causeway, spawn → each cube, and each cube → its bridge.
  Terrain is destructible dirt/stone/granite with sloped (ramp) surfaces; metal appears
  only in objective foundations and spawn shells.

## Files

| File | Purpose |
| --- | --- |
| `Maps/map_sr2_tidebreak.bnlbin` | payload (schema 4, 4-byte cells) |
| `catalogue/map-tidebreak-20261206/map_sr2_tidebreak.card.json` | new CDB `map` card (complete document, no `_rev`) |
| `tools/build_tidebreak_map.py` | deterministic generator for both; `--check` verifies |
| `tools/validate_tidebreak_map.py` | independent rule checks (below) |
| `tests/BNLReloadedServer.TidebreakMapFixture` | loads both through the server's own code |
| `docs/tidebreak-validation.json` | validator report for the committed payload |

SHA-256: payload `ef93a8dde372efdd241ca14c49fd0cf71daeea5d27141f6facec538a5e48a6e5`,
card `251e4e38714e6837622d7d23993c0e263f84050a2d2427f87affdd96c47c60c7`.

## Validation

```text
python tools/build_tidebreak_map.py --check
python tools/validate_tidebreak_map.py --cards <public-catalogue.json>
dotnet run -c Release --project tests/BNLReloadedServer.TidebreakMapFixture -- <public-catalogue.json>
```

Validator (all pass): exact mirror of blocks, force-field teams and slopes; three
objectives per team, mirrored, at reference spacing and behind the build barrier; metal
under every objective footprint and clear volume plus headroom above; both spawn rooms
sealed, 240 locked cells, metal/force-field walls, doors owned by the right team; every
solid block connected to a stability anchor (same rule as `MapBinary.InitStabilityData`,
including the slope-face and grounded-block rules); for each team, walking routes
(≤1-block step up with jump headroom, ≤4-block drop, above the kill line, own-team doors
only) from spawn to every objective and drop point **and back**; drops on the centre
line on solid ground; no open sightline between the two spawns' east doors.

Each check was confirmed to fail on a deliberately broken copy (floating block, missing
cube metal, holed spawn roof, centre removed, blast walls removed).

Fixture (2,556,602 checks, pass with the 2026-12-01 live catalogue dump): the card
replicates as a `CardMap`; `MapDatabase` finds and deserializes the payload;
`GetCubeCount` and `CasualMapPool.CountCubes` return 3; every unit resolves to a card
with one base / line-1 / line-2 per team; runtime `MapBinary` (with stability
initialization) equals the client snapshot cell for cell; every block id has a card;
spawn fill is passable no-build; force fields belong to their side; objectives stand on
indestructible floating metal; spawn points lie inside the locked rooms; the `MapData`
wire record round-trips.

Not covered: a live match. Balance and feel (sightlines from the lookout, bridge
pressure on the front cube, match length) need a playtest.

## Rollout (each step needs authorization)

1. Upload the preview `infrastructure/bnl-reborn-downloads/site/images/maps/tidebreak-v1.png`
   (client repository) to `https://blocknload.cc/images/maps/tidebreak-v1.png`. It is a
   rendered overview; replace it with an in-game screenshot after the playtest.
2. Install `Maps/map_sr2_tidebreak.bnlbin` in the server's shared `Maps` directory
   (binary rollouts preserve that directory, so copy it explicitly). Until step 3,
   `MapPoolReconciler` logs it as a `.bnlbin` without a card; that is harmless.
3. Create the CDB card from the `.card.json` (new document, `PUT`). The catalogue watcher
   picks it up; no client release is needed because terrain arrives in the zone snapshot.
4. Add `map_sr2_tidebreak` to `map_list.custom` (guarded patch) so it can be picked in a
   custom match, and playtest it there.
5. Only after the playtest add it to `friendly` (it is a 3-cube map, so 5v5-eligible),
   and publish the player note on all four note surfaces with that release.
