# Terraria Input Lab

TerraBlind 的单人输入实验模式。真实玩家用自己的角色示范，Agent 用独立的 Hosted Bot 练习。两者可以同时行动。旧 Agent 和导航不参与。

Single-player TerraBlind experiment. The human demonstrates on their own character while the agent sends timed input to a separate hosted bot. Both can act at the same time.

## Build and run / 构建和运行

```sh
python3 scripts/dev_client.py build --role agent
python3 tests/Experiments/TerrariaInputLab/run.py
```

启动前登录 Codex CLI。进入专用单人测试世界后，聊天框输入 `/lab 向右走几步，然后停下`。实验 Bot 在你附近生成。启动器打印实验数据目录，示范和 `codex.log` 都保存在那里。

Sign in to the Codex CLI first. In the single-player test world, type `/lab Walk a few steps right, then stop`. A temporary bot spawns beside your character. The launcher prints the data directory for demonstrations and `codex.log`.

## Operator interface / 操作接口

| Path | Meaning / 含义 |
| --- | --- |
| `observation.json` | Latest idle bot snapshot. Includes actor slot, pixel position and velocity, inventory [item type, count, prefix], and local tile rows. / Bot 空闲时的状态，含角色编号、位置、速度、背包和局部地图。 |
| `input.json` | One request at a time. Write a temporary file beside it and rename it into place. / 每次提交一条请求，先写临时文件再重命名。 |
| `result.json` | Wait for the matching ID. Covers initial player state, final tick and tile changes in the observed region during the request. `finished` means the input finished. / 按 ID 等结果，包含人物初始状态、最后一帧及过程中观测到的格子变化。 |
| `record-human` | Create this empty file to begin a demonstration, remove it to stop. / 创建空文件开始录制，移除文件结束。 |
| `demonstrations/*.jsonl` | One file per human demonstration. Rows contain the human actor slot, held controls and aim, state before and after, and local tile changes. / 每段人工示范独立保存，按 tick 记录玩家编号、按键、瞄准、前后状态和局部格子变化。 |

Use `/labrecord` to start recording and again to stop. Use `/labnote I climbed the slope to get within reach` to attach an explanation to your most recent demonstration. The next task receives the note with the recording filename.

在聊天框输入 `/labrecord` 开始录制，再输入一次结束。用 `/labnote 我上坡是为了够到那一格` 给最近一段示范加说明。下一次任务会收到这句话和录制文件名。

```json
{"id":"example","segments":[
  {"ticks":6,"input":{"right":true}},
  {"ticks":3,"input":{}},
  {"ticks":1,"input":{"hotbar":2,"x":1992,"y":936,"useItem":true,"smartCursor":false}},
  {"ticks":1,"input":{}}
]}
```

Controls / 控制: `left right up down jump useItem interact grapple hotbar x y smartCursor`. Omitted buttons release. Cursor coordinates are world pixels. The terrain contains 25×17 tiles including slopes, half blocks, wall IDs, and liquids. Capture covers the local player update and that window. Use consecutive recording rows to infer press and release edges.

## Agent loop / 模型循环

The runner sends the task, bot state and recent effects to Codex. Codex can read demonstration files and returns either one batch of player inputs or a message. The runner sends the inputs and waits for matching game results. Tasks are limited to 30 decisions per submission.

启动器把任务、Bot 观测和近期变化交给 Codex。Codex 可读取示范文件，返回一批按键输入或一条回复。启动器下发按键并等待游戏结果，然后继续下一轮。每次提交最多 30 轮决策。

Continuous movement can use a JavaScript policy instead of repeated model calls. The model returns `{"policy":"function step(o) { ... }"}`. The bot invokes it once per tick with its current position, velocity, dimensions and local tiles. The script returns `{input:{right:true}}` or `{done:true}`. The receipt reports the measured position, moving ticks, jump presses and the first jump position. A script can run for up to 1800 ticks per submission.

连续行动可以由模型一次生成 JavaScript 控制脚本。脚本每 tick 读取 Bot 的位置、速度、尺寸和地形，输出基础输入。回执记录实际终点、移动 tick 数、跳跃输入次数和第一次起跳的位置。启动器每个任务只提取一次示范的按键变化和轨迹采样，原始逐 tick 记录仍可读取。

## Jev per-tick control / Jev 逐 tick 控制

Build and enable `InputLabProbe` alongside TerraBlind in an isolated client save directory. Copy a naturally generated world to `Worlds/Checks.wld`, set `TB_TICK_LAB` to an empty directory and supply `TYPESAFE_API_KEY`. Launch with `-inputlabjev`. The client creates a disposable local character and asks Jev to move six tiles east from spawn on the original terrain.

在独立存档目录加载 `InputLabProbe` 和 TerraBlind。复制一份自然生成的世界到 `Worlds/Checks.wld`，设置空目录 `TB_TICK_LAB` 和 `TYPESAFE_API_KEY`，用 `-inputlabjev` 启动。实验以临时本地角色出生，自带光芒药水效果，从原始地形出发向右走六格。

`TickInput` defines the keyboard, mouse and hotbar state for one tick. The client waits for one answer, advances one 1/60-second simulation tick, and records the choice, position and wall-clock latency in `frames.jsonl`. It exits on completion, death, 180 decision ticks, or a decision error.

`TickInput` 定义单 tick 的键盘、鼠标和快捷栏状态。每次拿到答案才推进一帧，`frames.jsonl` 记录所选输入、位置和现实等待时间。完成、死亡、累计 180 个决策 tick 或决策出错时退出，结果写入 `jev-tick.json`。

Set `TB_TICK_SCENARIO=double-jump` or `TB_TICK_SCENARIO=platform` to try a natural ledge. The probe selects original terrain, places the test character on a lower surface and measures an ordinary jump before equipping a Cloud in a Bottle or supplying wooden platforms in slot 4. `site.json` records the terrain and `first-request.json` records the initial question and options. The experiment can run with the client in the background.

设置 `TB_TICK_SCENARIO=double-jump` 或 `TB_TICK_SCENARIO=platform` 可试自然高台。实验从原图挑选落脚点，先记录普通跳跃高度，再给二段跳饰品或在快捷栏第 4 格放入木平台。`site.json` 保存现场地形，`first-request.json` 保存第一次提问和选项。实验客户端可以在后台运行。

Add `-inputlablookahead` to the double-jump trial to send eight real-engine input replays to Jev as landing summaries. The client applies the selected sequence one tick at a time and replans if its position differs from the prediction by more than two pixels.

二段跳实验加上 `-inputlablookahead` 后，把八条真实引擎按键序列的落点结果交给 Jev。游戏逐帧执行选中的序列，实际位置偏离推演超过 2 像素时重新推演。

To try [NanoJev-MLX](https://github.com/bigqiao/NanoJev-MLX), start its local `serve_decisions.py` server and set `TB_NANOJEV_PORT` to its port. The double-jump lookahead trial sends the simulated landing results as a Choice to `127.0.0.1`.

先启动 [NanoJev-MLX](https://github.com/bigqiao/NanoJev-MLX) 的本地 `serve_decisions.py`，再把端口填入 `TB_NANOJEV_PORT`。二段跳推演实验会把候选落地结果作为单选题发给 `127.0.0.1`。

Use `-inputlabhidden` to start with the experiment window hidden. `frames.jsonl` records whether the window had focus for each executed tick.

加上 `-inputlabhidden` 可隐藏实验窗口。`frames.jsonl` 记录每个执行 tick 的窗口焦点状态。

Set `TB_WATER_RESCUE=baseline` or `controller` with `TB_TICK_SCENARIO=walk` to compare the existing navigation tool against retaining the navigation destination through a manual Recall Potion input. This mode runs at the normal game clock. Set `TB_WATER_DEEP=1` for deep water without construction supplies and `TB_WATER_CRITICAL=1` for one starting HP. Use separate copies of the same natural world for the two runs. `water-trial.json` records actual surfacing, recall and route restart.

设置 `TB_TICK_SCENARIO=walk` 和 `TB_WATER_RESCUE=baseline` 或 `controller`，对照旧导航与「用原版输入回城后续接原目标」。游戏以正常时钟运行。`TB_WATER_DEEP=1` 选深水场景且只给回忆药水，`TB_WATER_CRITICAL=1` 将起始生命设为一滴。两组各用同一自然世界的独立副本，结果写入 `water-trial.json`。

## Mirrored slopes / 镜像斜坡

`../InputLabProbe` is the isolated client fixture. Build it into a temporary save directory and enable it alongside TerraBlind. Put a copy of a world at `Worlds/Checks.wld`, set `TB_INPUT_LAB` to a fresh absolute path, and launch with `-inputlabprobe`. It writes `probe.json` with the actor IDs, travel distance, wood count, and the four ground/elevated placement results. The saved world retains both slopes and clears the test placements.

将测试模组和 TerraBlind 放进同一个隔离存档目录，将测试世界副本命名为 `Worlds/Checks.wld`，设置 `TB_INPUT_LAB` 后加 `-inputlabprobe` 启动。结果在 `probe.json`。保存的地图保留两处斜坡并清除测试放下的木块，可供玩家演示。

For the continuous-input check, launch the same fixture with `-inputlabpolicy` instead. Place the generated JavaScript in `policy.js` inside the input directory. The fixture supplies `goalX` and runs the same script twice, moving the obstacle six tiles on the second run. Compare `policy-1.json` and `policy-2.json` for the actual endpoint and first jump position.

## Reese study / Reese 调查

本机 Reese 的 `Recorder.RecordSocket.AsyncSend` 按录制 tick 保存服务端发出的网络包，`ReplayTimelinePlayer` 补记加入、离开、死亡事件。可借鉴时间线和回放结构。教学轨还需要客户端按键、光标及对应的动作结果，因此本实验在客户端单独采集。第一版以走、跳、挪站位和放置为验收范围，覆盖的输入见上表。

The installed Reese build writes outbound server packets with recording ticks via `Recorder.RecordSocket.AsyncSend`. `ReplayTimelinePlayer` adds join, leave and death events. Its timeline is a useful model for replay. The teaching trace also needs client controls and cursor aim, captured separately here. The initial playtest covers walking, jumping, repositioning and placement.
