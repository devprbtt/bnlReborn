# Cannon proximity

Edit the numeric field `data.detection_radius` on CDB card `unit_device_generic_cannon`. The patch in `catalogue-patches/cannon-proximity.patch.json` adds the field with a value of 10. It is guarded against a changed source revision.

- The value is a radius in map blocks, measured from the Cannon position in all three dimensions. Fractional values are supported. The boundary counts.
- Missing or null uses 10. Zero or a negative value disables activation.
- Eligible opponents are living active enemy players, bots and enemy practice targets. Active build fields separate the two sides. Ordinary terrain does not change proximity.
- The Cannon keeps its placed direction and normal cooldown. Leaving the zone prevents subsequent shots. Existing projectiles finish normally.
- The server uses the updated card on the next eligible cycle, including for already placed Cannons. A server with the CouchDB watcher disabled needs its normal catalogue reload. The client card format is unchanged.

Run `tests/BNLReloadedServer.DeviceTerrainFixture` with a catalogue JSON export and the testing map to verify behavior.
