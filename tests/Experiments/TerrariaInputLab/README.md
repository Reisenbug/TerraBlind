# Terraria Input Lab

TerraBlind 的单人输入实验模式。真实玩家用自己的角色示范，Agent 用独立的 Hosted Bot 练习。两者可以同时行动。旧 Agent 和导航不参与。

Single-player TerraBlind experiment. The human demonstrates on their own character while the agent sends timed input to a separate hosted bot. Both can act at the same time.

## Build and run / 构建和运行

```sh
python3 scripts/dev_client.py build --role agent
lab_dir=$(mktemp -d /tmp/terraria-input-lab.XXXXXX)
TB_INPUT_LAB="$lab_dir" python3 scripts/dev_client.py run --role agent
```

进入专用单人测试世界后自动在你附近生成 Bot。实验 Bot 随本次进世界创建，示范文件留在 `lab_dir`。

Enter a dedicated single-player test world. A temporary bot spawns beside your character. Demonstrations remain in `lab_dir`.

## Operator interface / 操作接口

| Path | Meaning / 含义 |
| --- | --- |
| `observation.json` | Latest idle bot snapshot. Includes actor slot, pixel position and velocity, inventory [item type, count, prefix], and local tile rows. / Bot 空闲时的状态，含角色编号、位置、速度、背包和局部地图。 |
| `input.json` | One request at a time. Write a temporary file beside it and rename it into place. / 每次提交一条请求，先写临时文件再重命名。 |
| `result.json` | Wait for the matching ID. Covers initial player state, final tick and tile changes in the observed region during the request. `finished` means the input finished. / 按 ID 等结果，包含人物初始状态、最后一帧及过程中观测到的格子变化。 |
| `record-human` | Create this empty file to begin a demonstration, remove it to stop. / 创建空文件开始录制，移除文件结束。 |
| `demonstrations/*.jsonl` | One file per human demonstration. Rows contain the human actor slot, held controls and aim, state before and after, and local tile changes. / 每段人工示范独立保存，按 tick 记录玩家编号、按键、瞄准、前后状态和局部格子变化。 |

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
