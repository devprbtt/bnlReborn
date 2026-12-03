# Nigel rifle 30 m falloff — 2026-12-03

Swift Shot and Spot Shot lose 2 points of full player damage, from 36 to 34. Full critical damage is 55.25. Falloff begins at 30 m instead of 40 m, with 55% damage retained at the existing 100 m limit. The reticle and English weapon stats reflect the new threshold.

Only these two rifle documents change. Rifle ADS, hip-fire spread, airborne spread, world damage and the revolver retain their current values.

The generator `tools/prepare_nigel_falloff_30.py` uses a fresh live document capture. Apply the plan with `tools/apply_six_hero_balance.py --expected-card-count 2`, running preflight before apply. Its private rollback snapshot contains the full pre-edit rifle cards.
