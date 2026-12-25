# PvP 玩家示范 / Human duel capture

仅用于一次性本地副本。场地上方和两端开放，便于钩爪和绕行。双方可以改变地形。玩家先整理物品或搭掩体，关背包后按 F6 开战，任一方死亡停止本局采集。复活保护结束后，自动重置场地与双方装备和血量，等待再次按 F6。Mac 功能键可能需要配合 Fn。每次重新启动使用新副本。

Use a disposable local save. The arena is open above and on both sides for hooks and flanking. Both players can modify terrain. Arrange the hotbar or build cover, close the inventory and press F6 to start (Fn+F6 on some Macs). Capture ends on the first death. Once respawn protection ends, the arena, equipment and health reset for both players. Press F6 again when ready. Start each new client with a fresh copy.

## Local setup

1. Build a local tModLoader test mod named `Pvp08` using `Pvp08.cs.txt` as its C# source. Reference the current TerraBlind assembly and set `modReferences = TerraBlind` in the test mod's build.txt.
2. Copy both mods, the Youmu player files, the 11-video world files, config.json and input profiles.json into a new isolated tModLoader save directory. Enable only TerraBlind and Pvp08. Create an empty `trial-only` subdirectory there.
3. Set `PVP08` to the exact absolute path passed to `-tmlsavedirectory`. Capture stdout. The bot uses the local macOS TerraBlind TypeSafe configuration and live decisions. `TB_PROBE=1` tests close combat with the bot two tiles to the right and five below the player, starts automatically and exits after at most 480 combat frames. Leave it unset for a human demonstration.

## Trace

Split stdout from `ARENA` through `FINISH` to include equipment and preparations for each `round`. Use `ARENA` for player IDs and `START` for the first combat frame. Match records by game tick. Input and projectile spawns at tick T can change the state in FRAME T+1.

- `FRAME` records tick, player, top-left X/Y, width, height, velocity X/Y, facing, controls, zero-based slot, item type, animation, item time, HP, grapple count, jump timer, immunity timer, CanHitLine, slot 3 and slot 4 stack sizes. Positions are in pixels.
- `INPUT` records tick, human controls, slot, world cursor X/Y and targeted tile X/Y. L/R/U/D are directions, J jump, G grapple, A use item, T interact.
- `GEAR` records player, one-based slot, type, prefix and display name at setup. Slot 1 holds The Undertaker, 2 a Bone Pickaxe, 3 wood platforms, 4 wood, 5 is empty and 6 holds a Legendary Muramasa. `EQUIP` records the equipped Ruby Hook.
- `BASE` records the first observed occupied tiles near either actor. `TILE` records tick, tile X/Y, old and new type. Empty is -1. Both append the current slope and half-block flag. These observations include pre-fight building and do not identify the builder.
- `PATH` records damaging projectile positions at each AI update, including multiple updates per tick. Pair the owner and identity with the latest corresponding `SHOT`.
- `SHOT`, `HOOK` and `MELEE` record spawns, grapple states and melee rectangles. Use `HURT` for damage events. CanHitLine alone does not establish whether a projectile hit.
