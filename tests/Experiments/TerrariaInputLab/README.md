# Terraria Input Lab

独立的单人 tModLoader 实验 Mod。实验服只启用 Terraria Input Lab。Agent 通过文件读局部状态、提交定长的玩家输入片段。人工示范逐 tick 存到另一个目录。

Standalone single-player tModLoader experiment. Enable only Terraria Input Lab for the trial. The agent reads local state and submits timed player input. Human demonstrations are stored separately, one row per captured tick.

## Build and run / 构建和运行

```sh
tml="$HOME/Library/Application Support/Steam/steamapps/common/tModLoader"
dotnet build tests/Experiments/TerrariaInputLab/TerrariaInputLab.csproj \
  "-p:TmlTargetsPath=$tml/tMLMod.targets" \
  '-p:ExtraBuildModFlags=-tmlsavedirectory /tmp/terraria-input-lab-build'
```

包在 `/tmp/terraria-input-lab-build/Mods/TerrariaInputLab.tmod`。启动独立客户端时设置 `TB_INPUT_LAB` 为新实验目录的绝对路径，用单人世界。

The package is at `/tmp/terraria-input-lab-build/Mods/TerrariaInputLab.tmod`. Set `TB_INPUT_LAB` to a fresh absolute directory when launching the isolated client, then enter a single-player world.

## Operator interface / 操作接口

| Path | Meaning / 含义 |
| --- | --- |
| `observation.json` | Latest idle snapshot. Player position and velocity in pixels, inventory entries as [item type, count, prefix], and local tile rows with top-left tile coordinates. / 空闲时最新现场，含人物像素位置、速度、背包和带原点的局部地图。 |
| `input.json` | One request at a time. Write a temporary file beside it and rename it into place. / 每次提交一条请求，先写临时文件再重命名。 |
| `result.json` | Wait for the matching ID. Covers initial player state, final tick and tile changes in the observed region during the request. `finished` means the input finished. / 按 ID 等结果，包含人物初始状态、最后一帧及过程中观测到的格子变化。 |
| `record-human` | Create this empty file to begin a demonstration, remove it to stop. / 创建空文件开始录制，移除文件结束。 |
| `demonstrations/*.jsonl` | A separate file for each demonstration. Each row contains held controls and aim, state before and after, and local tile changes. / 每段示范独立保存，每行记录按住的控制、瞄准、前后状态和局部格子变化。 |

```json
{"id":"example","segments":[
  {"ticks":6,"input":{"right":true}},
  {"ticks":3,"input":{}},
  {"ticks":1,"input":{"hotbar":2,"x":1992,"y":936,"useItem":true,"smartCursor":false}},
  {"ticks":1,"input":{}}
]}
```

Controls / 控制: `left right up down jump useItem interact grapple hotbar x y smartCursor`. Omitted buttons release. Cursor coordinates are world pixels. The terrain contains 25×17 tiles including slopes, half blocks, wall IDs, and liquids. Capture covers the local player update and that window. Use consecutive recording rows to infer press and release edges.

## Agent prompt / 提示词

> Control the Terraria character using input segments. Read the current observation and any relevant human demonstration. After each sequence, inspect what changed and choose your next input.

> 用输入片段控制 Terraria 角色。先看现场和相关的人类示范。每段操作结束后，检查实际变化，再决定下一段输入。

## Reese study / Reese 调查

本机 Reese 的 `Recorder.RecordSocket.AsyncSend` 按录制 tick 保存服务端发出的网络包，`ReplayTimelinePlayer` 补记加入、离开、死亡事件。可借鉴时间线和回放结构。教学轨还需要客户端按键、光标及对应的动作结果，因此本实验在客户端单独采集。第一版以走、跳、挪站位和放置为验收范围，覆盖的输入见上表。

The installed Reese build writes outbound server packets with recording ticks via `Recorder.RecordSocket.AsyncSend`. `ReplayTimelinePlayer` adds join, leave and death events. Its timeline is a useful model for replay. The teaching trace also needs client controls and cursor aim, captured separately here. The initial playtest covers walking, jumping, repositioning and placement.
