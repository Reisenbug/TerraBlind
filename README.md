# TerraBlind

[中文](#中文) · [English](#english)

带上 AI 队友一起玩泰拉瑞亚。你可以让几个 Bot 分头采矿、钓鱼和搭平台，也可以教一个队友用模组武器，在 Boss 战中直接告诉它该往哪边走。

Bring AI teammates into Terraria. Send them off to mine, fish and build an arena, or teach a teammate to use a modded weapon and call out where to move during a boss fight.

**[下载 TerraBlind 2.1.0 · Download .tmod](https://github.com/Reisenbug/TerraBlind/releases/download/v2.1.0/TerraBlind.tmod)** · [玩家指南](docs/PLAYING.md#中文) · [Player guide](docs/PLAYING.md#english) · [Release notes](https://github.com/Reisenbug/TerraBlind/releases/tag/v2.1.0)

**tModLoader 2026.10.3.1 · Terraria 1.4.4.9** · 试玩前请备份人物和世界。Back up your characters and worlds before playing.

| [![五个 AI 队友和一名玩家](docs/cover-team-zh.png)](https://www.bilibili.com/video/BV1Cz2FzzEtS/) | [![Five AI teammates and one player](docs/cover-team-en.png)](https://www.youtube.com/watch?v=MWEmHpv6kaI) |
|:---:|:---:|
| [哔哩哔哩 · 当 AI 能流畅地和你一起玩泰拉瑞亚，甚至是模组……](https://www.bilibili.com/video/BV1Cz2FzzEtS/) | [YouTube · What If AI Could Keep Up With You in Modded Terraria?](https://www.youtube.com/watch?v=MWEmHpv6kaI) |

### 模型配置 / Model setup

**主模型**负责对话、规划和编写行动脚本。默认使用本机已安装并登录的 Codex CLI，也可改用支持工具调用的兼容 API。

**TerraBlind 高度依赖 Decision 模型**来快速判断谁来回应、是否绕路拿资源、如何选装和应战。请单独配置 OpenAI Decisions 或 TypeSafe 的 Jev。只配主模型仍能聊天和派任务。**登录 Codex 不会自动配置 Decision，后者可能单独计费。**

The **main model** handles conversation, planning and action scripts. Install and sign in to the Codex CLI locally, or configure a compatible API with tool calling.

**TerraBlind relies heavily on a Decision model** for quick choices about chat, loot, equipment and combat. Configure OpenAI Decisions or TypeSafe’s Jev separately. With just the main model, you can still chat and assign tasks. **Signing in to Codex does not enable Decision. Calls may be billed separately.**

<details>
<summary>早期演示与验证记录 · Earlier demos and tests</summary>

## Agent 任务 / Agent task

给 Agent 一条采集指令，它可以在执行期间处理沿途机会。一次受控测试中，Agent 收集生命水晶，途中响应箱子事件、搜刮箱子，然后恢复采集。宿主核验了 10 颗水晶和箱中战利品。该测试预置资源与箱子，用传送替代导航。[验证范围](Agent/README.md#验证)

In a controlled run, the agent collected Life Crystals, reacted to a nearby chest, looted it, and resumed gathering. The game host verified all 10 crystals and the chest loot. The fixture placed the resources and chest and used teleportation for navigation. [Validation details](Agent/README.md#验证)

## 战斗与早期流程 / Combat and early automation

**Jev 驱动的 Boss 战 / Jev-driven boss fights**

| [![Jev 打穿大师模式肉前全 Boss](docs/cover-jev-zh.png)](https://www.bilibili.com/video/BV1Boe26JEh4/) | [![Jev fights every pre-Hardmode boss on Master difficulty](docs/cover-jev-en.png)](https://www.youtube.com/watch?v=g6CADbjBhlk) |
|:---:|:---:|
| [哔哩哔哩](https://www.bilibili.com/video/BV1Boe26JEh4/) | [YouTube](https://www.youtube.com/watch?v=g6CADbjBhlk) |

**早期纯代码流程：击败肉山 / Earlier code-only Wall of Flesh run**

| [![14 分钟击败肉山](docs/cover-zh.jpg)](https://www.bilibili.com/video/BV1PmbP6ZEJc/) | [![Wall of Flesh in 14 minutes](docs/cover-en.jpg)](https://www.youtube.com/watch?v=5fHr4ESr6os) |
|:---:|:---:|
| [哔哩哔哩](https://www.bilibili.com/video/BV1PmbP6ZEJc/) | [YouTube](https://www.youtube.com/watch?v=5fHr4ESr6os) |

早期固定流程从 `/start` 到击败肉山，用时14分15秒（三倍速）。该演示的辅助设置见下文。

The earlier fixed pipeline takes 14 minutes 15 seconds at 3× speed. Its assistance settings are described below.

</details>

---

## 中文

### 我们在解决什么

模型思考需要时间，游戏世界每一帧都在变化。TerraBlind 探索的是：**如何让耗时的高层推理，驱动连贯、及时、能处理变化的实时行动。**

玩家通过自然语言给出目标，例如去丛林收集资源、制作装备，再准备一场 Boss 战。Agent 调查世界与配方，建立任务依赖，编写可执行策略，在行动过程中继续观察和调整。

当前重点是行动的连贯性、现场判断和执行效率。复杂长任务的稳定性、生存和失败恢复仍在迭代。

### 三个部分如何协作

| 部分 | 职责 | 具体做什么 |
| --- | --- | --- |
| **LLM Agent** | 理解目标、规划和改写策略 | 查询配方、物品与 Wiki；拆解任务；编写 JavaScript；准备后继和恢复脚本 |
| **Decision 模型** | 根据现场快速作出类型化判断 | Boss 走位；局部移动与武器选择；通过脚本接入沿途机会、路线和战术判断 |
| **游戏执行层** | 持续执行、测量与验证 | 感知世界；导航与物理推演；挖掘、放置、拾取、瞄准；输入交接与结果核验 |

~~~mermaid
flowchart TD
    User[自然语言目标] --> Agent[LLM Agent：调查与规划]
    Agent --> Plan[DAG：前置依赖与完成条件]
    Plan --> Script[JavaScript 策略与技能]
    World[真实游戏状态] --> Agent
    World --> Decision[Decision：现场判断]
    Decision --> Script
    Script --> Runtime[执行层：持续操作与逐帧控制]
    Decision --> Runtime
    Runtime --> World
    World --> Verify[宿主：验证实际结果]
    Verify --> Plan
    Verify --> Agent
~~~

**慢循环**调查未知、修改计划和准备策略。**快循环**在游戏内执行已经准备好的行为，处理事件，并使用 Decision 判断现场选择。模型准备下一步时，当前后台动作可以继续运行；已保存的后继脚本由宿主按依赖与验收结果调度。

### Agent 写代码来玩游戏

Agent 通过 `run_script` 执行 JavaScript，用 `tool(...)` 组合游戏能力。策略里可以有循环、条件、库存检查和事件处理，例如边赶路边关注附近资源，完成一段采集后继续下一项。

这是一种 **Code as Policies** 的思路：模型把行为写成在游戏里运行的程序，再根据新事实修改它。

已有的执行机制包括：

- **任务 DAG**：表达共享前置、依赖和完成条件，按真实库存、永久生命、装备、位置、击杀等状态验收。
- **后台动作**：以句柄查询、暂停和续接导航、采集或战斗，保留原任务与进度。
- **途中反应**：用 `on(...)` 注册现场处理；用 `task_policy` 让策略覆盖整项任务。
- **技能库**：通过 `script_program` 保存、读取和修订 JavaScript，以 `skill(...)` 复用。
- **恢复证据**：保留失败参数、执行结果和现场状态，供 Agent 核对与调整。

目标完成由宿主读取游戏状态验证。详细接口见 [Agent/README.md](Agent/README.md)。

### Decision 与本地闪避

本地代码会预测短时间内的移动和碰撞，选择风险较低的动作。敌人变向、新弹幕出现，或所有路线都有危险时，Bot 仍会受伤。关闭 **Boss 走位决策** 后，本地闪避照常运行。

启用 **Decision** 和 **Boss 走位决策** 并配置 OpenAI Decisions 或 [Jev](https://docs.typesafe.ai) 后，你可以在战斗中说“靠我近点”。Bot 会优先考虑能靠近你的走位，同时继续避险。

Boss 战的输入包含玩家与 Boss 状态、部件、弹幕、运动方向、地形边界和当前可用动作。移动选择表达**方向及水平、竖直幅度**，由当前装备对应的执行方式支撑，例如普通移动、跳跃、二段跳、钩爪或坐骑。瞄准、动作时序和可用性检查由执行层处理。

Boss 策略文本位于 [Jev/Fight/BossBook.cs](Jev/Fight/BossBook.cs)，可通过配置中的 `BossPlaybook` 调整。[早期 Jev 实战演示](https://www.bilibili.com/video/BV1Boe26JEh4/)展示了大师模式肉前 Boss 战。

普通战斗与 PvP 也有移动、射界、武器和弹道处理。Agent 的 JavaScript 可通过 `jev_judge` 接入快速判断；候选移动可结合物理推演，并在执行前复核当前状态。

模组配置里的 **OpenAI Decisions API 密钥** 优先于自动选择。留空时依次检查 `TERRABLIND_OPENAI_DECISIONS_KEY`、仅本人可读写的 `~/.terrablind_openai_decisions_key`，默认回退到 TypeSafe。也可以用 `TERRABLIND_DECISION_PROVIDER=openai` 配合 `OPENAI_API_KEY`，或用 `TERRABLIND_DECISION_PROVIDER=typesafe` 跳过自动检测。改环境变量或文件后重启游戏。每个 Bot 可单独指定服务或关闭 Decision。模组配置会明文保存填写的密钥，分享配置前请移除。

### 开始使用

1. 备份存档，把当前构建的 `TerraBlind.tmod` 放进 tModLoader 的 `Mods` 目录并启用。
2. 打开模组配置 → TerraBlind → 内置 Agent。选择已在本机登录的 **Codex**，或填写兼容 API 的密钥、地址和支持工具调用的模型名。
3. 打开 **启用 Decision 快速决策**，填入有 Decisions 权限的 OpenAI 密钥或 TypeSafe 密钥。**Codex 快速模式** 只控制主模型的速度和额度消耗。
4. 单人进世界，打开背包，点装备栏左侧 **+**。底部显示默认服务，悬停查看配置提示。创建或载入角色，点头像，发「跟我走」，走几步再停下看它有没有跟上。
5. **设置 → 检查连接** 只测主模型。在设置底部或上下文用量上悬停，查看本次进世界以来本客户端所有 Bot 的 Decision 请求次数，包含失败尝试。多 Bot 和战斗可能显著增加调用。费用以服务商账单为准。

~~~text
帮我制作一个工作台
去丛林寻找生命水晶，顺路搜刮箱子
/goal 收集材料制作荆棘旋刃，然后召唤并击败蜂王
/goal status
/goal pause
/goal resume
stop
~~~

这些是任务输入示例，复杂任务的完成情况取决于装备、世界与当前执行能力。Codex 后端支持 `/goal`，宿主按任务状态调度后续执行。

Codex 后端由 mod 自动启动本机 `codex app-server`。API 后端在配置中填写 Key、Base URL 和模型名。后端配置、AI 玩家绑定及工具说明见 [内置 Agent 文档](Agent/README.md)。

Jev Key 的读取顺序是：模组配置 → 仓库根目录 `.env` → 环境变量 `TYPESAFE_API_KEY`。参考 [.env.example](.env.example)。

### 早期固定流程：速通肉山

在模组设置中启用「开发者控制」后，可用 `/start` 运行早期手工编排的肉山流程。在种子 `1.1.2.38154567` 上完成过完整演示。

该流程的早期演示使用了常驻鱼鳃与光芒、木材补给、部分岩浆与交互范围辅助，以及 [DragonLens](https://github.com/ScalarVector1/DragonLens) 的关闭刷怪、无敌和倍速功能。相关配置与修改应随演示一起披露。

### 开发与验证

源码放在 `tModLoader/ModSources/TerraBlind/`。独立开发客户端可使用：

~~~sh
dotnet run --project tests/Agent/AgentTests.csproj
python3 scripts/dev_client.py build --role agent
python3 scripts/dev_client.py run --role agent
~~~

脚本输出独立保存目录、日志位置和 HTTP 端口。普通客户端默认接口地址为 `http://127.0.0.1:17878`，独立 Agent 客户端默认端口为 `17879`。

验证分为独立逻辑检查、真实引擎场景和完整实机任务。任务效果同时看完成结果、停留时间、受伤与死亡、动作衔接和模型调用开销。

| 目录 | 内容 |
| --- | --- |
| `Agent/` | 模型后端、任务 DAG、脚本运行时、技能、事件观察与恢复 |
| `Jev/` | 决策模型、Boss 策略、快速战斗判断和显示 |
| `Perception/` | 游戏状态、地形观测、物理状态与推演 |
| `Nav/` | 导航、移动规划、执行衔接与生存辅助 |
| `Actions/` | 挖掘、放置、使用物品、合成等动作 |
| `Flow/`、`Build/` | 固定流程、战斗协调与建造 |
| `Infra/`、`Debug/` | HTTP 接口、配置、日志和调试显示 |

常用日志：`TerraBlindLogs/latest/jump_trace.log` 为主时间线，`events/` 按类别记录，`runs/` 保存单次导航现场。`/vis on`、`/vis off` 控制调试图层。

更多资料：[Agent 文档](Agent/README.md) · [能力清单](CAPABILITIES.md) · [搭桥边界情况](docs/BRIDGE_CASES.md)

项目全程使用 AI 编程工具辅助开发；需求定义、方案审查、方向调整与实机测试由作者负责。

### 单人 Bot 队友

在单人世界打开背包，点装备栏左侧的 **+** 添加队友。可在 AI 面板创建、发消息、切换镜头和接管操作。Bot 随世界保存，未完成的指令会在重进后暂停待续。安装方式和按键见[玩家指南](docs/PLAYING.md#中文)。

Bot 的执行方式参考了 ErkySSC。感谢 Erky 和 [ErkySSC](https://steamcommunity.com/sharedfiles/filedetails/?id=3639850705)。

### License

[MIT](LICENSE)

---

## English

### The problem

Model reasoning takes time while a live game keeps changing every frame. TerraBlind explores **how slower planning can drive continuous, timely action that adapts to the situation**.

A player gives a natural-language objective. The agent investigates the world and recipes, plans dependencies, writes executable behavior, and observes and revises it during execution. The current focus is continuity, contextual decisions and efficiency. Reliability, survival and recovery in complex tasks remain under active development.

### Architecture and Code as Policies

| Component | Responsibility |
| --- | --- |
| **LLM agent** | Understand objectives, query knowledge, build task DAGs, write JavaScript, prepare successors and recovery |
| **Decision model** | Make fast typed choices for boss movement and script-driven local tactics, weapons and opportunities |
| **Game runtime** | Observe the world, navigate, forecast movement, mine, place, collect, aim, coordinate input and verify outcomes |

The slow loop investigates and prepares behavior. The fast loop executes prepared behavior inside the game and handles local events. Background actions can keep running while the agent prepares changes; the host schedules saved successors after checking their prerequisites and completion conditions.

The agent uses `run_script` to execute JavaScript, composing game capabilities through `tool(...)`. Programs can contain loops, conditions, inventory checks and event handlers. The runtime provides task DAGs, background action handles, `step(...)` checkpoints, `on(...)` reactions, task-wide policies and a versioned JavaScript skill library.

Failed actions retain evidence for inspection and recovery. The host verifies task completion against actual game state. See [Agent/README.md](Agent/README.md) for the interfaces and configuration.

### Decision and local dodging

Local code predicts movement and collisions over a short time window and picks lower-risk moves. New projectiles, sudden turns and unavoidable hits can still cost health. Turning off **Boss movement decisions** keeps local dodging active.

With **Enable Decision** and **Boss movement decisions** on and OpenAI Decisions or [Jev](https://docs.typesafe.ai) configured, you can say “Stay close to me” mid-fight. The bot favors moves that bring it closer while it dodges.

Boss observations include the player, boss parts, projectiles, motion, terrain boundaries and available actions. Movement decisions express a direction and a magnitude for each axis; execution uses the available movement abilities and equipment. Code handles aiming, timing and availability checks.

Boss instructions live in [Jev/Fight/BossBook.cs](Jev/Fight/BossBook.cs) and can be adjusted through `BossPlaybook` in the mod config. The [earlier Jev demo](https://www.youtube.com/watch?v=g6CADbjBhlk) shows the pre-Hardmode bosses on Master difficulty.

Ordinary combat and PvP also include movement, line-of-fire, weapon and projectile handling. Agent scripts can call `jev_judge` for contextual decisions, combine candidates with movement forecasts, and revalidate before execution.

The **OpenAI Decisions API key** in Mod Config takes priority over automatic selection. Leave it blank to check `TERRABLIND_OPENAI_DECISIONS_KEY`, then the owner-only file `~/.terrablind_openai_decisions_key`, with TypeSafe as the default fallback. You can also set `TERRABLIND_DECISION_PROVIDER=openai` with `OPENAI_API_KEY`, or use `TERRABLIND_DECISION_PROVIDER=typesafe` to skip detection. Restart after editing files or environment variables. Each bot can override the provider or turn Decision off. Mod Config stores entered keys in plain text. Remove them before sharing settings.

### Getting started

1. Back up your saves, copy the current build of `TerraBlind.tmod` to tModLoader's `Mods` directory and enable it.
2. In Mod Configuration → TerraBlind → Built-in Agent, choose local **Codex** and sign in locally, or enter a compatible API key, base URL and tool-calling model name.
3. Turn on **Enable Decision** and enter an OpenAI key with Decisions access or a TypeSafe key. **Codex Fast Mode** only affects the main model's speed and allowance.
4. In single-player, open your inventory and click **+** beside the equipment slots. Hover over the defaults for setup help. Create or load a character, click their portrait and send “Follow me.” Walk a few steps and stop to check that they follow.
5. **Settings → Check connection** tests only the main model. Hover over the settings footer or context usage to see Decision requests from all bots on this client since world entry, including failed attempts. Multiple bots and combat can drive up usage. Check your provider for actual charges.

~~~text
Craft a workbench for me
Explore the jungle for life crystals and loot nearby chests
/goal Gather materials, craft a Thorn Chakram, then summon and defeat Queen Bee
/goal status
/goal pause
/goal resume
stop
~~~

Results for complex tasks depend on the world, equipment and current execution capabilities. The Codex backend supports `/goal` for long-running objectives scheduled by the host.

The mod starts local `codex app-server` for the Codex backend. The API backend uses the configured key, base URL and model name. Configuration and AI-player binding are documented in [Agent/README.md](Agent/README.md).

Jev reads its key from the mod config, then the repository `.env`, then `TYPESAFE_API_KEY`. See [.env.example](.env.example).

### Earlier code-only milestone

Enable Developer controls in the mod settings to run the early Wall of Flesh demo with `/start`. The recorded run used seed `1.1.2.38154567` and took 14 minutes 15 seconds at 3× speed.

That demonstration used Gills and Shine, wood supplies, selected lava and interaction-range assistance, and DragonLens settings for disabled spawns, invincibility and fast-forward. These settings belong with the demonstration results.

### Development

Place the source in `tModLoader/ModSources/TerraBlind/`. For an isolated development client:

~~~sh
dotnet run --project tests/Agent/AgentTests.csproj
python3 scripts/dev_client.py build --role agent
python3 scripts/dev_client.py run --role agent
~~~

The scripts print the isolated save directory, log location and HTTP port. The normal HTTP port is `17878`; the isolated agent client defaults to `17879`.

Validation covers isolated logic, native-engine scenarios and complete game runs. Track completion together with stationary time, damage and deaths, action handoffs and model usage.

Key directories are `Agent/` for planning and script execution, `Jev/` for typed decisions, `Perception/` for observation and forecasting, `Nav/` for navigation, and `Actions/` for game actions. `Flow/` and `Build/` contain the earlier pipeline and construction; `Infra/` and `Debug/` provide configuration, HTTP access and diagnostics.

Main logs are under `TerraBlindLogs/latest/`: `jump_trace.log`, categorized `events/`, and per-navigation `runs/`. Use `/vis on` and `/vis off` for the debug overlay.

Further reading: [Agent documentation](Agent/README.md) · [Capabilities](CAPABILITIES.md) · [Bridge edge cases](docs/BRIDGE_CASES.md).

The project is developed with AI coding tools. The author defines requirements, reviews designs, steers development and tests in game.

### Single-player bot teammate

In single-player, open your inventory and click **+** next to the equipment slots. Create a bot, send instructions, switch cameras or take control from the AI panel. The world saves the bot and queues unfinished instructions for manual resume. See the [player guide](docs/PLAYING.md#english) for setup and controls.

Thanks to Erky and [ErkySSC](https://steamcommunity.com/sharedfiles/filedetails/?id=3639850705) for the bot execution design.

### License

[MIT](LICENSE)
