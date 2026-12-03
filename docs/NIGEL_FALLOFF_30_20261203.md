# Nigel rifle 30 m falloff — 2026-12-03

Swift Shot and Spot Shot lose 2 points of full player damage, from 36 to 34. Full critical damage is 55.25. Falloff begins at 30 m instead of 40 m, with 55% damage retained at the existing 100 m limit. The reticle and English weapon stats reflect the new threshold.

Only these two rifle documents change. Rifle ADS, hip-fire spread, airborne spread, world damage and the revolver retain their current values.

The generator `tools/prepare_nigel_falloff_30.py` uses a fresh live document capture. Apply the plan with `tools/apply_six_hero_balance.py --expected-card-count 2`, running preflight before apply. Its private rollback snapshot contains the full pre-edit rifle cards.

## Live verification

Both cards were applied from `a948900`. All eight changed fields matched CouchDB and the live catalogue, and the full live card comparison preserved the other fields and the revolver. The engine fixture passed 84 checks for this change and 82 for the previous ADS tuning. All six guarded writer scenarios passed. The service stayed active with no error-priority journal entries during the update.

The rollback snapshot is `/root/config-backups/six-hero-balance-20261203T224129Z`. It contains the previous 40 m and 36-damage values.
