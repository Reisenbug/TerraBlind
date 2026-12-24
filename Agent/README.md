# 内置 Agent

TerraBlind 在模组内运行游戏 Agent。模型调查世界、规划目标并编写 JavaScript，游戏宿主执行动作、处理现场事件并核验结果。

## 上手

1. 安装并启用 TerraBlind。版本与下载见[项目首页](../README.md#开始使用)。
2. 在模组配置的「内置 Agent」中启用 Agent 并选择后端。
3. 带 10 个木材进入世界，打开背包，点右侧 **+** 创建或载入 Bot。点头像打开消息框，发送「帮我制作一个工作台」，完成后查看背包。

| 后端 | 配置 |
| --- | --- |
| 本机 Codex（默认） | 安装 Codex CLI。使用 ChatGPT 订阅时运行 `codex login`。也可以直接使用 CLI 已配置的第三方服务。模型名留空沿用 CLI 的选择，已有配置可清空旧型号。找不到 CLI 时填入可执行文件完整路径。 |
| OpenAI 兼容 API | 关闭「使用 Codex 后端」，填写 API Key、Base URL 和模型名。模型须支持 Chat Completions 工具调用。 |
| DeepSeek 官方 API | 使用 `https://api.deepseek.com`、DeepSeek API Key 和 `deepseek-flash`。也可选 `deepseek-v4-pro`，该模型接收地图和界面的结构化数据。 |
| Jev | 需要独立的 TypeSafe API Key。在模组配置中填写，按需开启战斗功能。 |

多套 API 可以保存在「API Profiles」。每套填写名称、Base URL、Key 和模型。在「Active API Profile」选 0 使用旧配置，选 1 使用列表里的第一套，以此类推。切换对下一条任务生效，旧后端的对话历史不会发送给新后端。

With **Use Codex backend** enabled, run `codex login` to use your ChatGPT subscription or use a provider configured in the Codex CLI. Leave **Codex model** blank to use the CLI model. Clear any old model override when switching providers. The startup check does not send a model request.

Save multiple OpenAI-compatible backends under **API Profiles**. Set **Active API Profile** to 0 for the original settings or 1 for the first profile. Switching applies to the next task and starts a fresh API conversation.

To use DeepSeek, disable the Codex backend, set **Base URL** to `https://api.deepseek.com`, and enter your DeepSeek key and model. `deepseek-flash` accepts map and UI images. With `deepseek-v4-pro`, the agent uses structured map and UI data. In both modes, the **AI** panel accepts instructions in its message field.

单人世界启用内置 Agent 并载入 Bot 后，按 Enter 直接聊天即可。普通发言会发给 AI 面板选中的 Bot，关掉面板仍然有效。多人公共聊天不会转发给 Bot。

In single-player with the built-in Agent enabled and a bot loaded, press Enter and type normally. The bot selected in the AI panel receives your messages even when the panel is closed. Multiplayer public chat stays separate.

在单人世界，可以通过 Bot 面板的「传送到 Bot」或点击地图上的 Bot 头像免费传送。In single-player, use **Teleport to Bot** in the panel or click its map icon. No Wormhole Potion is required.

Agent 的本机 API 配置保存在客户端。多人模式下，由 AI 客户端启用 `AiClient`，绑定后由所有者发送指令。

~~~text
/tb status
/tb stop
/tb /goal 去丛林收集生命水晶，顺路搜刮箱子
/tb /goal status
/tb /goal pause
/tb /goal resume
/ai list
/ai <玩家编号> bind
/ai <玩家编号> task <自然语言指令>
~~~

`/goal` 使用 Codex 后端。任务进度和动作句柄属于当前世界会话。Agent 提问时，用原指令入口回答。

## 执行机制

1. **规划。** Agent 查询地形、背包、配方等事实，用 DAG 表达任务依赖与完成条件。
2. **行动。** 每个节点可保存 JavaScript 行为。模型准备后续步骤期间，已经开始的后台动作可继续运行。
3. **处理变化。** 脚本可为事件注册处理逻辑。执行层在失败时保留动作参数、结果和现场证据，供 Agent 调整计划或续接动作。
4. **验证。** 游戏宿主检查背包物品、永久生命、装备、位置或击杀等实际条件，再标记节点完成并推进其依赖项。

## 脚本接口

脚本在模组内执行，`tool(name, args)` 等待游戏工具并返回结构化结果。下面的脚本查询附近箱子并尝试搜刮第一个候选，返回实际的工具结果。

~~~javascript
const found = tool('find_tiles', {name: 'Containers', n: 1, max_dist: 30});
if (found.error) return found;
const chest = found.tiles?.[0];
if (!chest) return {found: false};
return tool('collect_treasure', {x: chest.x, y: chest.y});
~~~

| 接口 | 用途 |
| --- | --- |
| `task_plan`、`task_plan_patch`、`task_step` | 创建与调整计划，查询和验收节点 |
| `action_start`、`action_query`、`action_control` | 在后台运行、查询、暂停与续接动作 |
| `action_queue` | 预排后继动作，由宿主在前序完成并释放操作后交接 |
| `on(...)`、`watch`、`task_policy` | 响应现场变化，设置任务期间复用的反应 |
| `script_program`、`skill(...)` | 保存、修订和复用带版本的 JavaScript 技能 |
| `jev_judge` | 让 Jev 从脚本提供的候选中作出快速判断 |

工具的完整参数见 [Tools.json](Tools.json)。模型可读的运行约定见 [System.txt](System.txt)。

动作脚本结束时，回执的 `handoff` 会说明后台动作是否仍在运行、是否需要模型复核，或是否应交给宿主验收并推进。已准备好的 DAG 后继由宿主接手。

When an action script returns, its `handoff` tells the caller whether a background action is still running, model review is needed, or the host should verify the node and advance. The host starts prepared DAG successors.

## 自由探索 / Free exploration

在单人世界打开 **AI** 面板、创建或选中 Bot，然后点 **自由发育**。Bot 会根据现有装备和现场选择下一步。可在同一面板暂停、继续或停止。重进世界后用 **继续** 接回已保存的指令。

In a single-player world, open the **AI** panel, add or select a bot, and choose **Explore**. The bot chooses what to do based on its equipment and surroundings. Use the same panel to pause, resume, or stop. After rejoining the world, use **Resume** to pick up saved exploration.

也可以为 Codex 发起自由探索目标。 You can also start a free exploration goal with Codex.

~~~text
/tb /goal Explore freely. Choose your route, collect useful finds, and keep exploring until I stop you.
~~~

发现问题时，点 DragonLens 的 **Pause** 按钮，或者按你给这个按钮绑定的键。它会冻结单人世界，TerraBlind 会暂停 Agent，并把现场坐标、血量、当前工具和导航状态写入 `exploration_paused` 日志。用同一个按钮解冻，输入 `/tb /goal resume` 继续原目标。

Use DragonLens **Pause**, or its assigned keybind, when you see a problem. DragonLens freezes the single-player world. TerraBlind stops the agent and writes an `exploration_paused` event with the location, health, active tool, and navigation status. Use the same button to unfreeze, then enter `/tb /goal resume` to continue the goal.

## 原版制作与 Mod 按键 / Native crafting and mod keybinds

| 接口 / API | 用法 / Usage |
| --- | --- |
| `craft_recipes` → `craft_recipe` | 打开背包后查询可用配方索引，制作一次并把成品留在鼠标上。Open the inventory, look up an available recipe index, and craft once onto the cursor. |
| `craft_into_inventory` | 用原版配方批量制作并存进背包。旧脚本中的 `craft` 调用应改用此入口。Batch-craft into the inventory using vanilla recipes. Migrate old `craft` calls to this tool. |
| `mod_input_list` → `mod_input` | 按 Mod 内部名查询已注册的按键，再用 `ModName/KeyName` 按下并释放。List registered keybinds by internal mod name, then press and release a binding by `ModName/KeyName`. |

`mod_input` 走 tModLoader 的 `ModPlayer.ProcessTriggers`，支持按下、保持和释放。Mod 用 `KeybindLoader.RegisterKeybind` 注册的输入会自动被发现。派发回执只确认按键已交给游戏，实际效果请查游戏状态。

`mod_input` delivers press, hold, and release through tModLoader's `ModPlayer.ProcessTriggers`. Bindings registered through `KeybindLoader.RegisterKeybind` are discovered automatically. Check game state to verify the mod's response.

~~~javascript
const bindings = tool('mod_input_list', {mod: 'MyMod'});
const key = bindings.keys.find(key => key === 'MyMod/ActivateAbility');
return key ? tool('mod_input', {key, frames: 1}) : {error: 'binding_not_found'};
~~~

## 储物容器 / Storage containers

先用原版交互打开容器，再用 `slot_state` 读取其 ID。世界箱子、小猪存钱罐、保险箱、护卫熔炉和虚空袋共用这套接口。Open the container through normal game interaction, then read its ID with `slot_state`. This applies to world chests, Piggy Banks, Safes, Defender's Forges, and Void Vaults.

| 操作 / Operation | 调用 / Call |
| --- | --- |
| 全部取出 / Loot All | `loot_all({expected_container})` |
| 全部存入、快速堆叠、补货、整理 / Deposit All, Quick Stack, Restock, Sort Items | `container_action({action, expected_container})`，`action` 分别是 `deposit_all`、`quick_stack`、`restock`、`sort_items`。 |
| 重命名世界箱子 / Rename a world chest | `container_action({action:'rename', expected_container, name})`，空字符串恢复默认名称。An empty name resets it. |
| 切换虚空袋自动拾取 / Toggle Void Vault auto-pickup | `container_action({action:'toggle_void_vacuum', expected_container})` |
| 单槽操作 / Click an individual slot | `slot_click` with `section:'container'` and the slot, cursor, and container values from `slot_state`. 用对应槽位的原版左右键语义。 |

多人游戏里，改名沿用原版时机，在关闭或切换箱子时提交。In multiplayer, the game sends the new name when the chest is closed or switched, as it does for a manual rename.

~~~javascript
const open = tool('slot_state', {section: 'container', slot: 0});
if ('error' in open) return open;
return tool('container_action', {action: 'quick_stack', expected_container: open.container});
~~~

## 小型蓝图和压力板 / Block patterns and pressure plates

**蓝图暂未完成 / Blueprint support is incomplete.** 目前是固定站位施工，8×8 是单份图的尺寸上限，实际放置范围由原版判定。自动选站位、跨区施工与整栋建筑验收待实现。The current builder works from one stance; autonomous repositioning, multi-area construction and whole-building verification are pending.

- `block_region({x,y,width,height})` 读取附近最多 8×8 格的前景。把返回的 `width`、`height` 和 `cells` 保存到技能里，将来用对应的新左上角执行 `build_block_pattern`。Capture up to 8×8 foreground tiles. Save the size and relative cells in a script program, then pass them to `build_block_pattern` at a new origin.
- 蓝图支持普通完整砖和半砖。施工需要现有支撑、足够的建材与可达格；半砖需要锤子。先查目标占用，最后逐格比较类型和形态。The builder uses existing supports, building material and a hammer. It checks occupied cells before building and verifies the final block types and shapes. Furniture, walls and slopes are outside the pattern format.
- `nav_to({x,y,mode:'stand',avoid_pressure_plates:true})` 在每帧导航输入前检查普通压力板，发现后报告坐标并停下。The per-frame guard stops navigation on a nearby vanilla pressure plate. This check covers navigation input and cannot prevent displacement by enemies or independent triggers.

~~~javascript
// input.pattern = saved block_region result / 已保存的蓝图
return skill('build_block_pattern', 0, {x: input.x, y: input.y, pattern: input.pattern});
~~~

~~~javascript
// allow_removal permits disarming an observed plate from mining range / 允许在挖掘范围内拆除已发现压力板
return skill('travel_disarm_plates', 0, {x: input.x, y: input.y, allow_removal: true});
~~~

## 晶塔、重铸和钓鱼 / Pylons, reforging, and fishing

| 功能 / Feature | 用法 / Usage |
| --- | --- |
| 晶塔 / Pylons | `pylon_list` 列出位置、附近晶塔与原版居民条件。传目的晶塔的 `x/y` 给 `pylon_use`，以实际抵达为准。List registered pylons, then request a destination with `pylon_use`. The game checks biome, residents, danger and mod rules. |
| 重铸 / Reforging | 和哥布林工匠对话进入重铸界面，用 `slot_click` 把物品放到 `reforge` 的 0 号槽。`reforge({action:'quote'})` 返回报价和快照。用 `roll`、`expected_item` 和 `max_cost` 重铸一次，回执含价格及新词缀。Open the Goblin Tinkerer's reforge menu and use slot 0 of `reforge`. Quote first, then roll with the quoted item and a copper price cap. |
| 钓鱼 / Fishing | `fish({action:'cast',slot,x,y})` 用快捷栏鱼竿抛竿。`fishing_status` 读血月和鱼漂。`fish({action:'wait_reel',slot,wait_seconds})` 等原版咬钩并收杆。Cast to a world tile, then wait and reel in one call. Confirm the catch from inventory or an observed NPC spawn. |

## 常用组合动作 / Common action combinations

- `container_transfer({direction:'take',expected_container,item_type,count})` 在已打开的容器和普通背包之间定量转移，`deposit` 为存入。空间或来源不足时看实际 `transferred`。Transfer a quantity between the open container and inventory slots 0–49. The receipt reports the actual quantity, including partial transfers.
- `craft_to_slot({item_type,slot,crafts:1})` 从当前可用配方制作到指定槽。`crafts` 是制作次数，`deposited` 是物品件数。若产物无法放下，产物留在光标上供后续处理。Craft into an exact inventory slot. The receipt distinguishes recipe runs from items deposited, and reports any output left on the cursor.

## 世界右键 / World right-click

`interact({x,y})` 在原版交互距离内右键世界格。箱子继续返回 `opened` 和容器 ID；门、开关和矿车分别依据门的实际状态、目标格变化和坐骑状态报告结果。通用 `handled` 回执配 `verified:false` 时，可另查实际效果。

`interact({x,y})` right-clicks a world tile in native reach. Chests retain their `opened` receipt and container ID. Doors, switches, and minecarts report observed state changes. For other tiles, `handled` with `verified:false` means the input was accepted and its effect needs a separate check.

## 验证

~~~sh
dotnet run --project tests/Agent/AgentTests.csproj
./check.sh
~~~

离线测试覆盖计划、事件、脚本和后端协议，编译检查需要 tModLoader 构建环境。

原生客户端验证使用独立存档。先构建 Agent 开发包，再为引擎测试指定一个可复制的世界：

~~~sh
python3 scripts/dev_client.py build --role agent
python3 tests/Agent/Engine/run.py --world "/path/to/World.wld" --continuation
~~~

引擎测试启动器面向 macOS，从当前检出目录的 Agent 开发构建中读取 `.tmod`，并把 `--world` 指定的 `.wld` 复制进独立存档。`--continuation` 使用预置资源验证采集句柄的暂停与恢复。带 `--live` 等真实模型模式的测试会消耗模型额度，具体模式见 `--help`。

一次受控原生客户端联调中，模型处理了箱子事件，搜刮后恢复原采集句柄，宿主核验最终库存为 10 颗生命水晶并确认箱中战利品已入包。资源和箱子由测试预置，移动用传送替代。自然地图的长任务须单独实测导航、生存与执行衔接。
