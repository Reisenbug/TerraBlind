# PvP 玩家示范 / Human duel capture

仅用于一次性本地副本。保留中心左右各 85 格的地板，在两端外侧各加 90 格高的木墙，上方开放。双方只佩戴云朵瓶和赫尔墨斯靴。关背包后按 H 开战，任一方死亡停止本局采集。复活保护结束后，自动重置场地与双方装备和血量，等待再次按 H。每次重新启动使用新副本。

Use a disposable local save. The floor extends 85 tiles to either side of center. Wooden walls rise 90 tiles just beyond both ends. The ceiling is open. Both players wear only a Cloud in a Bottle and Hermes Boots. Close the inventory and press H to start. Capture ends on the first death. Once respawn protection ends, the arena, equipment and health reset for both players. Press H again when ready. Start each new client with a fresh copy.

## Local setup

1. Build a local tModLoader test mod named `Pvp08` using `Pvp08.cs.txt` as its C# source. Reference the current TerraBlind assembly and set `modReferences = TerraBlind` in the test mod's build.txt.
2. Copy both mods, the Youmu player files, the 11-video world files, config.json and input profiles.json into a new isolated tModLoader save directory. Enable only TerraBlind and Pvp08. Create an empty `trial-only` subdirectory there.
3. Set `PVP08` to the exact absolute path passed to `-tmlsavedirectory`. Capture stdout. Myon uses OpenAI Decisions for live PvP. Verify `provider=openai` in the duel start log. `TB_PROBE=1` tests close combat with the bot two tiles to the right and five below the player, starts automatically and exits after at most 480 combat frames. Leave it unset for a human demonstration.

## Terrain probe

`TB_TERRAIN_PROBE=contact` 让双方从同一高度、相距三格开局。决策固定选择远程，验证临场换剑、伤害及拉开后切回远程。加 `PVP08_RIFLE=1` 可复测连发水枪。这个测试不调用在线对战决策，不能当作实战录像。

`TB_TERRAIN_PROBE=contact` starts the players three tiles apart on level ground. The test supplies a fixed ranged decision to isolate the combat driver's sword switch, hit and return to ranged fire. Add `PVP08_RIFLE=1` for the burst rifle. Keep this probe separate from live decision footage.

用 `TB_TERRAIN_PROBE=box` 让 Youmu 留在封闭木屋内，Myon 从墙外约 20 格处开始。加 `TB_TERRAIN_MIRROR=1` 可左右对调。检查 `FRAME` 里的切镐、`TILE` 里的开口和随后 `HURT` 里的命中。此自动测试可以在后台运行，录像时禁用。

With `TB_TERRAIN_PROBE=box`, Youmu stays inside a sealed wooden enclosure and Myon starts about 20 tiles away. Use `TB_TERRAIN_MIRROR=1` to swap sides. Check `FRAME` for the pickaxe, `TILE` for the opening and `HURT` for a subsequent hit. This automated probe can run in the background and is disabled during filming.

真人对练及地形探针仅授权 Myon 在每局重置的 171 × 40 格内挖掘和放置。地板、两侧边墙和场外区域受保护。设置 `TB_TERRAIN_PROBE=1` 自动复现第五局末的木墙、屋顶和三格斜平台。Youmu 从实测站位用夺命枪射击，Myon 从左方约 40 格开始实战决策。1200 帧或任一方死亡时退出。

Human duels and the terrain probe grant Myon mining and placement only within the 171 × 40 tiles cleared each round. The floor, side walls and outside tiles are protected. Set `TB_TERRAIN_PROBE=1` to recreate the final round-five firing position, wooden wall, roof and sloped platforms. Youmu aims The Undertaker toward Myon within the elevation range recorded during the final burst. Myon starts about 40 tiles to the left and uses live decisions. This tests the geometry with new movement and shots. It stops on death or after 1,200 ticks. Check `ARENA_TERRAIN`, `BASE`, `TILE`, `FRAME`, `SHOT` and `HURT` for permissions, cover changes and damage in both directions.

## Grapple probe

`TB_HOOK_PROBE=1` skips AI decisions and drives Youmu toward a stationary target 136 tiles to the right using the PvP movement executor. Use `TB_HOOK_PROBE=-1` to mirror the trial to the left. It samples the game each tick and advances the decision sequence every 18 ticks. Only the first decision requests a grapple. Subsequent decisions request ordinary forward movement to exercise automatic chaining. The first two latches are unopposed. At the third latch the fixture spawns one opposing bullet. It exits within eight tiles of the target or after 480 ticks.

Check `HOOK_INPUT`, `FRAME` and `HOOK` for acceleration, horizontal speed after release and the next launch. Match `HOOK_BULLET` to a PvP `HURT` and verify recovery while attached. A `FINISH` line alone only indicates that the probe ended.

`TB_TERRAIN_DEFEND=1` swaps the human and bot in the firing-slit fixture. Press H to attack as Youmu. The defender uses the fixture's ordinary gun input until it takes damage or the sightline opens. Crossing over a solid roof no longer ends the hold. `BREACH` marks the handoff to live PvP decisions. Adding `TB_PROBE=1` runs a short automatic firing check.

## Trace

Split stdout from `ARENA` through `FINISH` to include equipment and preparations for each `round`. Use `ARENA` for player IDs and `START` for the first combat frame. Match records by game tick. Input and projectile spawns at tick T can change the state in FRAME T+1.

- `FRAME` records tick, player, top-left X/Y, width, height, velocity X/Y, facing, controls, zero-based slot, item type, animation, item time, HP, grapple count, jump timer, immunity timer, CanHitLine, slot 3 and slot 4 stack sizes. Positions are in pixels.
- `INPUT` records tick, human controls, slot, world cursor X/Y and targeted tile X/Y. L/R/U/D are directions, J jump, G grapple, A use item, T interact.
- `GEAR` records player, one-based slot, type, prefix and display name at setup. Slot 1 holds The Undertaker (Kappa Water Rifle with `PVP08_RIFLE=1`), 2 a Bone Pickaxe, 3 wood platforms, 4 wood, 5 is empty and 6 holds a Legendary Volcano. `EQUIP` records the equipped Ruby Hook.
- `BASE` records the first observed occupied tiles near either actor. `TILE` records tick, tile X/Y, old and new type. Empty is -1. Both append the current slope and half-block flag. These observations include pre-fight building and do not identify the builder.
- `PATH` records damaging projectile positions at each AI update, including multiple updates per tick. Pair the owner and identity with the latest corresponding `SHOT`.
- `SHOT`, `HOOK` and `MELEE` record spawns, grapple states and melee rectangles. Use `HURT` for damage events. CanHitLine alone does not establish whether a projectile hit.
