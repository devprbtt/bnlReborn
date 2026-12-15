# Astarella saucer rework (prepared)

Fly Away Bad Guy keeps its 50% flight speed bonus. A 20% reserve ammo reduction replaces the previous player damage penalty.

| Setting | Default | Fly Away Bad Guy |
| --- | --- | --- |
| Player damage | 24 | 24 |
| Reserve ammo | 18 | 14.4 |
| Block damage | 26 | 26 |
| Knockback force / midair | 8.5 / 8.5 | 8.5 / 8.5 |
| Launch speed | 1 | 1.5 |
| Acceleration / speed cap | 100 / 100 | 150 / 150 |
| Reload | 2 seconds | 2 seconds |

Client and server store reserve ammo as a float. The perk retains 80% of the normal reserve, including fractional ammo during regeneration. Both variants keep a three-shot magazine, 1.17 ammo regeneration, the 0.85-second movement timeout and manual detonation.

`python tools/rework_astarella_saucers.py` runs read-only on the host. `--from-file catalogue.json` plans offline. Only explicit `--apply` writes: guarded by current CouchDB revisions, all-card preflight, private original/planned backups and readback; partial failures attempt reverse-order revision-guarded rollback. Catalogue reload handles activation without a server restart. This is not a multi-document atomic database transaction; apply with no active matches to avoid mixed catalogue reads.

Run `python -B tests/test_astarella_saucers.py` for the five regression tests. A read-only production check on December 15, 2026 identified four changes covering the perk projectile, launcher, perk description and shop description. Activation is pending.
