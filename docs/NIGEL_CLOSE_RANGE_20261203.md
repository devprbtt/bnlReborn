# Nigel rifle close-range balance — 2026-12-03

This catalogue patch covers Swift Shot and Spot Shot. ADS FOV increases from 20° to 30°. Player damage is reduced by 10% across the existing falloff curve. At full damage that is 40 to 36 body damage and 65 to 58.5 critical damage. World damage, revolver, recoil, hip-fire cone and 40–100 m falloff are preserved.

Grounded ADS spread and shot bloom are zero for standing, crouching and walking. ADS settles in the first rendered update before the shot. The existing precast is set to 1 ms so it still yields after long sessions. Airborne hip-fire keeps its previous cone. Airborne ADS keeps the previous effective cone of 15° on Swift Shot and 15.5° on Spot Shot. The Spot Shot effect and ADS movement speed are preserved.

Use the revision-guarded patch in `catalogue/nigel-close-range-20261203/nigel-close-range.patch.json` with `tools/apply_six_hero_balance.py --expected-card-count 2`. Preflight checks both live revisions. Applying creates a private snapshot of both documents before writing and reads back each full document. The generator `tools/prepare_nigel_close_range.py` works offline from a live capture. The existing catalogue change feed can apply the values without a server restart.

The Nigel engine and wire fixture covers damage through 100 m, unchanged falloff and world damage, ADS FOV, spread, movement and the precast. The guarded writer fixture covers dry run, idempotency, revision drift, successful apply and rollback.

## Live application

Both cards were applied and all 16 changed fields were verified in CouchDB and in the running catalogue at server revision `a6e675ad84f6`. The service stayed active. The private rollback snapshot is `/root/config-backups/six-hero-balance-20261203T223310Z`.

Validation passed 76 engine and wire checks, six guarded-writer scenarios and 24 Unity checks using the native bloom and shot ray calculation. Players can reconnect to refresh their catalogue. A live match was outside the validation run.
