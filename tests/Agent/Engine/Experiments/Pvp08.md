# PvP 玩家示范 / Human duel capture

仅用于一次性本地副本。保留中心左右各 85 格的地板，在两端外侧各加 90 格高的木墙，上方开放。双方只佩戴云朵瓶和赫尔墨斯靴。关背包后按 H 开战，任一方死亡停止本局采集。复活保护结束后，自动重置场地与双方装备和血量，等待再次按 H。每次重新启动使用新副本。

Use a disposable local save. The floor extends 85 tiles to either side of center. Wooden walls rise 90 tiles just beyond both ends. The ceiling is open. Both players wear only a Cloud in a Bottle and Hermes Boots. Close the inventory and press H to start. Capture ends on the first death. Once respawn protection ends, the arena, equipment and health reset for both players. Press H again when ready. Start each new client with a fresh copy.

## Local setup

1. Build a local tModLoader test mod named `Pvp08` using `Pvp08.cs.txt` as its C# source. Reference the current TerraBlind assembly and set `modReferences = TerraBlind` in the test mod's build.txt.
2. Copy both mods, the Youmu player files, the 11-video world files, config.json and input profiles.json into a new isolated tModLoader save directory. Enable only TerraBlind and Pvp08. Create an empty `trial-only` subdirectory there.
3. Set `PVP08` to the exact absolute path passed to `-tmlsavedirectory`. Capture stdout. The bot uses the local macOS TerraBlind TypeSafe configuration and live decisions. `TB_PROBE=1` tests close combat with the bot two tiles to the right and five below the player, starts automatically and exits after at most 480 combat frames. Leave it unset for a human demonstration.

## Grapple probe

`TB_HOOK_PROBE=1` skips AI decisions and drives Youmu toward a stationary target 136 tiles to the right using the PvP movement executor. Use `TB_HOOK_PROBE=-1` to mirror the trial to the left. It samples the game each tick and advances the decision sequence every 18 ticks. Only the first decision requests a grapple. Subsequent decisions request ordinary forward movement to exercise automatic chaining. The first two latches are unopposed. At the third latch the fixture spawns one opposing bullet. It exits within eight tiles of the target or after 480 ticks.

Check `HOOK_INPUT`, `FRAME` and `HOOK` for acceleration, horizontal speed after release and the next launch. Match `HOOK_BULLET` to a PvP `HURT` and verify recovery while attached. A `FINISH` line alone only indicates that the probe ended.

## Trace

Split stdout from `ARENA` through `FINISH` to include equipment and preparations for each `round`. Use `ARENA` for player IDs and `START` for the first combat frame. Match records by game tick. Input and projectile spawns at tick T can change the state in FRAME T+1.

- `FRAME` records tick, player, top-left X/Y, width, height, velocity X/Y, facing, controls, zero-based slot, item type, animation, item time, HP, grapple count, jump timer, immunity timer, CanHitLine, slot 3 and slot 4 stack sizes. Positions are in pixels.
- `INPUT` records tick, human controls, slot, world cursor X/Y and targeted tile X/Y. L/R/U/D are directions, J jump, G grapple, A use item, T interact.
- `GEAR` records player, one-based slot, type, prefix and display name at setup. Slot 1 holds The Undertaker, 2 a Bone Pickaxe, 3 wood platforms, 4 wood, 5 is empty and 6 holds a Legendary Muramasa. `EQUIP` records the equipped Ruby Hook.
- `BASE` records the first observed occupied tiles near either actor. `TILE` records tick, tile X/Y, old and new type. Empty is -1. Both append the current slope and half-block flag. These observations include pre-fight building and do not identify the builder.
- `PATH` records damaging projectile positions at each AI update, including multiple updates per tick. Pair the owner and identity with the latest corresponding `SHOT`.
- `SHOT`, `HOOK` and `MELEE` record spawns, grapple states and melee rectangles. Use `HURT` for damage events. CanHitLine alone does not establish whether a projectile hit.
