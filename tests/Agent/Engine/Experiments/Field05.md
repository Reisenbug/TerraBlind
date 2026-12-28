# 05 实机开荒 / Field capture

仅用独立副本。准备一个世界，复制 100 血的 `Youmu.{plr,tplr}` 和 `bot_1.{plr,tplr}`。新世界自动载入 bot_1，保留两人存档中的背包、装备和属性。保留自然地形和刷怪。使用本人的显示、键位和鼠标配置，关闭音乐。短测同时关闭环境音和音效。

Use an isolated save with exactly one world and copies of 100 HP Youmu and bot_1. A fresh world loads bot_1 automatically. Both characters keep their saved inventories, equipment and stats. Keep natural spawns, terrain, display settings and input profiles. Mute music and silence all sound during probes.

- Build `Field05.cs.txt` as a separate local tModLoader mod named `Field05` with a reference to `TerraBlind`. Enable both in the copy.
- On Apple Silicon, run `swiftc -target arm64-apple-macos14.0 -parse-as-library -O WindowCapture.swift -o "$FIELD05/WindowCapture"` from this directory. Screen capture permission and hardware HEVC encoding are required.
- Set `FIELD05` to the exact isolated `-tmlsavedirectory` path containing an empty `trial-only` directory. Set `FIELD05_OUTPUT` to an existing writable directory. Use `FIELD05_PROBE=1` for a 7 s baseline and 16 s capture test with automatic exit. Use `0` for play.
- Check `FIELD_DISPLAY`, `FIELD_READY`, `WINDOW` and `VIDEO` in stdout. Only the recorder scales the video to 2560×1440. No audio or microphone track. F8 stops recording without quitting. Saving and exiting the world also stops recording.
- The MOV starts at the host timestamp in `.sync`. Subtract it from `.log` timestamps for edit time in seconds. Each `view` has tick, camera XY, zoom, player XY, bot XY, both HP, both item slots, game width and height, and mouse XY. Other events are `hit` and `hurt`.

正式录制按 F8 收尾，或正常保存退出。录像无声。剪辑时用日志时间减去 `.sync` 的首帧时间，按游戏尺寸映射镜头和角色位置。
