# Nigel rifle falloff at 25 m — 2026-12-03

Swift Shot and Spot Shot start losing damage after 25 m. Full damage is 34 body and 55.25 critical. The maximum range is 100 m, where the rifle retains 55% damage. The reticle and English weapon stats show 25 m.

The guarded patch covers the damage falloff, reticle and English description on each rifle. Prepare with `tools/prepare_nigel_falloff_30.py <baseline> <output> --range 25` and use `tools/apply_six_hero_balance.py <patch> --expected-card-count 2` for preflight and apply. The verification fixture passes 90 engine and wire checks and six guarded writer scenarios.

## Live result

The guarded update applied both cards from source `34a44ec`. All six fields match the running catalogue and both complete stored cards match the reviewed candidates. At 50 m the engine reports 28.9 body damage. The service stayed active. The private snapshot at `/root/config-backups/six-hero-balance-20261203T224755Z` restores the prior 30 m threshold.
