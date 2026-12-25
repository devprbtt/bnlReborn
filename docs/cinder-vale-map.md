# Cinder Vale: one Cube and a Base over lava (2026-12-24)

Status: payload, card and checks are prepared on `feature/map-cinder-vale-20261224`.
**Not deployed, in no pool, and not yet played in a real client.**

Player note for the release that adds it to a pool:
New map: Cinder Vale. Three bridges cross a lava valley to three Blockbuster pads.
Hold the ridge or the rooftops, then storm the mountain keep. One Cube and a Base.

## Brief and result

| Brief | In the map |
| --- | --- |
| Two objectives per team | `unit_shield_line_1_to_base` (Cube) and `unit_base_shield_rush` (Base), like Tiki Tower or The Causeway |
| Lava kill plane, granite bottom 3 high | Granite y 0-2 under all land and in the lava pools; lava plane and kill line at 3.5, so touching the bed is lethal |
| First objective: middle height, light defence | Cube on an open terrace (ground y 16): four stubs and one broken wall |
| Middle of the map at the same height | Mid plateau and all three pads: ground y 16 |
| Second objective: higher, fortified | Base in a walled keep (ground y 26): curtain wall, gatehouse, two towers, blast wall, breastworks, pavilion roof |
| Three lanes with varied separators | South: rock ridge with stone pillars and an arch. North: brick houses, hedges, garden walls, a street and a roof bridge |
| Three visible Blockbuster spots, same approach | Pads at z 22, 60 and 98 on the centre line, equal walking distance from each lane's bridge, identical cover positions |
| 3x3 metal under each drop | Exactly nine metal blocks, flush with the ground, centred on the marker |
| Dirt on top, stone below | One dirt layer on stone everywhere the ground is natural |
| Pillars, hills, valleys | Lava valley per side, two lookout hills per side, ridge, mountains, gate pillars, free-standing lava pillars |

The map is 201 x 56 x 121. The odd width is deliberate: a 3x3 pad can only be centred on
the mirror line when there is a centre column. The client clamps its 12-block chunks to the
map size, so the width needs no multiple.

## Layout (team 1; team 2 is the exact mirror)

- **Spawn cave** (x 5-14): sealed metal room in the mountain, three force-field exits.
- **Keep** (x 15-38): three ways in. The central stair leads to the gatehouse; the north and
  south mountain roads lead to side gates. Stairs inside reach the wall walk.
- **Terrace** (x 46-65): the Cube, with a ruined tower (south) and a timber post (north) on hills.
- **Valley** (x 65-83, floor y 9): one bridge per lane at y 16 (concrete slab, stone, timber),
  same length and width. The covered route runs underneath; lava pools lie between the lanes.
- **Mid** (x 83-100): three lanes, linked by the pass under the arch and by the village street.
  Vantage decks at y 24 cross both; each carries a resource drop.

## Files

| File | Purpose |
| --- | --- |
| `Maps/map_sr2_cinder_vale.bnlbin` | payload |
| `catalogue/map-cinder-vale-20261224/` | CDB card, and the release metadata with the objective roster for the map picker |
| `tools/build_cinder_vale_map.py` | deterministic generator; `--check` verifies the committed files |
| `tools/validate_cinder_vale_map.py` | independent checks of the payload |
| `tests/BNLReloadedServer.CinderValeMapFixture` | loads card and payload through the server's code |
| `tests/BNLReloadedServer.MapPlaytestFixture` | nine bots on any payload in a real zone |
| `docs/cinder-vale-validation.json` | validator report |

Trees are cut from The Causeway, Block Keep and Mountain Express at build time.

## Verification

```text
python tools/build_cinder_vale_map.py --check
python tools/validate_cinder_vale_map.py --cards <catalogue.json>
dotnet run -c Release --project tests/BNLReloadedServer.CinderValeMapFixture -- <catalogue.json>
dotnet run -c Release --project tests/BNLReloadedServer.MapPlaytestFixture -- <catalogue.json> <map> 240 <positions.csv>
```

Results on 2026-12-24 with the 2026-12-10 live catalogue dump:

- Validator: all checks pass. Thirteen deliberately broken copies (floating block, asymmetry, oversized
  pad, blocked sky, blocked sight, missing cover, missing granite, buried dirt, walled gate, holed spawn,
  cut bridge, demolished keep, blocked ridge) were each caught by the intended check.
- Every pad: 34 steps from either bridge end, 38 from the Cube terrace, 31 from the valley floor.
  From spawn the centre pad is 104 steps and the flank pads 127.
- From mid, the Cube is visible from 14% of sampled standing positions and the Base from none.
- Server fixture: 2,789,048 checks pass.
- Bot match (240 s of assault, nine bots): 23 deaths split 13/10, none in lava, no bot still for more
  than 18 s. Tiki Tower in the same run: 26 deaths, 14 near the lava plane, 81 s.

Limits: bots take the shortest way to the Cube, so all of them used the centre lane and the ridge; the
flank lanes are verified for routes, sight and cover only. No objective lost health in either bot match.
The landing of a real crate was not simulated (clients do that); the columns above the pads are clear and
the live match card has no random drop offset. Balance, feel and rendering need a playtest in the client.

## Rollout (each step needs authorization)

1. Upload `cinder-vale-v1.png` (client repository, `site/images/maps/`). It is a render; replace it
   with a screenshot after the playtest.
2. Copy the payload to the server's shared `Maps` directory.
3. Create the card with `catalogue_map_data` from the release metadata as its `data`, as Tidebreak did.
4. Add the id to `map_list.custom` and playtest. Consider `friendly` only after that.
