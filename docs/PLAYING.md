# Play Terraria with a bot teammate · 带 Bot 一起玩

[中文](#中文) · [English](#english)

## 中文

首次试玩只需要 tModLoader、带 AI 面板的 `TerraBlind.tmod`，以及一个可用的主 Agent 账号。直接开单人世界就能带 Bot 一起玩。

### 1. 安装模组

1. 备份人物与世界，下载 [TerraBlind 2.1.0](https://github.com/Reisenbug/TerraBlind/releases/download/v2.1.0/TerraBlind.tmod)。本版使用 tModLoader 2026.10.3.1 和 Terraria 1.4.4.9 构建。
2. 在 tModLoader 主菜单打开 **创意工坊 → 管理模组 → 打开模组文件夹（Open Mods Folders）**。如果打开了两个文件夹，把包放进名为 `Mods` 的那个。
3. 回到 **管理模组**，启用 TerraBlind 并重新加载模组。看到 TerraBlind 已启用后再进游戏。

### 2. 连接模型

打开 **模组配置（Mod Configuration）→ TerraBlind → 内置 Agent（Built-in Agent）**，确认 **启用内置 Agent** 已打开。下面两种主 Agent 接法选一个即可。

| 你手上有什么 | 怎么设置 |
| --- | --- |
| 已安装并登录本机 Codex CLI | 保持 **默认使用本机 Codex** 开启。如果找不到程序，在 **Codex 可执行文件路径** 填完整路径。 |
| 支持工具调用的 OpenAI 兼容 API | 关闭 **默认使用本机 Codex**，填写 **默认 API 密钥**、**默认 API 地址** 和 **默认 API 模型**。使用默认配置时，**API 配置编号** 填 `0`。 |

首次验证跟随可以先只配主模型。聊天分配、拾取、选装和战斗高度依赖 Decision。要启用这些快速判断，请打开 **启用 Decision 快速决策** 并单独配置 OpenAI Decisions 或 TypeSafe，可能产生额外费用。[Decision 配置与本地闪避](../README.md#decision-与本地闪避)

### 3. 进游戏并发第一条指令

1. 进入单人世界，打开背包，点装备栏左侧的 **+** 创建或载入 Bot。
2. 点 Bot 头像打开聊天面板。关掉背包后仍可聊天。需要测试连接时，点 **设置** → **检查连接**。
3. 点面板底部的消息框，输入「跟着我。我停下时在附近等我，我继续走就跟上。」按 Enter 或点 **发送（Send）**。
4. 在地表走一小段，再停下来。面板能看到自己发的指令和 Bot 的回复，游戏中可以直接看到 Bot 有没有跟上。拖动面板顶部的标题可以挪位置，点百分比按钮可以调透明度。

跟随试通后，可以发「跟我下这个洞，遇到箱子先告诉我」或「帮我把洞口附近的怪清一下，然后回来找我」。

选已有本地人物时，点 **作为 AI** 并确认。装备和进度会写回该人物存档。**Swarm** 仅保存在当前世界，重进仍在。新建时可以选择同步血蓝或复制装备，后者会复制穿戴装备和快捷栏里的武器、工具。

### 安装目录和升级

| 系统 | tModLoader 1.4.4 默认的手动安装目录 |
| --- | --- |
| Windows | `%USERPROFILE%\Documents\My Games\Terraria\tModLoader\Mods` |
| macOS | `~/Library/Application Support/Terraria/tModLoader/Mods` |
| Linux | `~/.local/share/Terraria/tModLoader/Mods`，或 `$XDG_DATA_HOME/Terraria/tModLoader/Mods` |

升级前备份保存目录里的 `Players` 和 `Worlds`。人物文件 `.plr` 和 `.tplr` 一起保留，世界文件 `.wld` 和 `.twld` 一起保留。预览分支或自定义保存目录以当前游戏打开的文件夹为准。[tModLoader 保存目录说明](https://github.com/tModLoader/tModLoader/wiki/Basic-tModLoader-Usage-Guide#saves)

如果重载后还是旧界面，先在「管理模组」核对 TerraBlind 的版本。若同时订阅了旧版创意工坊条目，先在 Steam 取消旧订阅，再重载手动安装的版本。

### 费用和发送的数据

- 主 Agent 用 ChatGPT 登录的 Codex 时，消耗该账号的 Codex 额度。用 API 时按模型服务商的费率计算，快速 Decision 的用量另计。一条指令可能触发多次请求。
- 一次约 6 分钟的玩家与 Bot 开荒中，主 Agent 记录约 58.8 万输入 token，其中约 54.5 万命中缓存，输出约 2,100 token。另记录 175 次脚本 Decision 请求。缓存命中、任务长度和模型都会影响实际花费，查账以服务商的用量页为准。
- 模型服务会收到 Bot 的指令、相关对话和工具返回的游戏信息，例如背包与附近地形。本机 Codex 由本机 CLI 发起模型请求。分享游戏日志前，先检查其中是否含有你的对话或其他私人信息。

### 一起玩

- **发指令**。打开背包，点要交谈的 Bot 头像。试试“下这个洞，沿途标一下箱子，等我一起开”。
- **镜头和接管**。点头像展开操作。双筒望远镜切换视角，方向键图标接管操作。再次点击对应按钮可以切回来。
- **传送**。单人模式下，从面板点 **传送**，或在地图上点 Bot 头像。
- **下次继续**。用游戏的「保存并退出」。Bot 随世界保存。回来后选中 Bot，点 **Resume** 恢复待续指令。
- **离队**。普通 Bot 可以保存并离队。解散 Swarm 会掉落其随身物品。
- **联机**。服务器、玩家客户端和 AI 客户端需安装同一版 TerraBlind。为 Bot 单独启动一个客户端，配好模型，在联机选人界面将它的角色切到 **AI** 后加入服务器。玩家打开背包，点该角色头像并选择 **绑定**。

### 卡住时

- 面板打不开或字打不进去，先核对游戏里加载的 TerraBlind 和 tModLoader 版本，再确认已经重新加载模组。
- API 配置缺项时，面板会提示要补哪一项。Bot 显示任务停止时，先看面板里的最后一条消息。Codex 启动失败时核对 CLI 登录和路径。API 的 401 通常要检查 Key，404 要检查 Base URL 和模型，429 要查看服务商的用量及频率限制。
- Windows 上，若游戏找不到已安装的 Codex，请在「Codex 可执行文件路径」中填 `codex.exe` 的完整路径。使用 npm 安装时，也可以填写对应的 `codex.cmd` 完整路径，TerraBlind 会查找该 npm 安装的原生程序。
- [提交问题](https://github.com/Reisenbug/TerraBlind/issues/new)时，请提供版本、模式、后端和启用的模组。再附上模型名、一句复现指令和错误附近的日志。先删掉 API Key 和私人对话。主日志在 tModLoader 保存目录的 `TerraBlindLogs/latest/jump_trace.log`。

## English

To start, you need tModLoader, a `TerraBlind.tmod` build with the AI panel, and a model account for the main agent. Try it in a single-player world first.

### 1. Install the mod

1. Back up your characters and worlds. Download [TerraBlind 2.1.0](https://github.com/Reisenbug/TerraBlind/releases/download/v2.1.0/TerraBlind.tmod), built with tModLoader 2026.10.3.1 and Terraria 1.4.4.9.
2. Choose **Workshop → Manage Mods → Open Mods Folders** in the main menu. If two folders open, put the file in the one named `Mods`.
3. Go back to **Manage Mods**, enable TerraBlind and reload mods before entering a world.

### 2. Connect a model

Open **Mod Configuration → TerraBlind → Built-in Agent** and check that **Enable Agent** is on. Pick one backend for the main agent.

| What you have | What to set |
| --- | --- |
| Codex CLI installed and signed in | Keep **Use local Codex by default** on. If the game cannot find Codex, set **Codex executable path** to the full path. |
| An OpenAI-compatible API with tool calling | Turn off **Use local Codex by default**. Fill in **Default API key**, **Default API URL** and **Default API model**. Leave **API profile** at `0` to use these fields. |

You can try following with just the main model. Chat routing, loot, gear and combat rely heavily on Decision. Turn on **Enable Decision** and configure OpenAI Decisions or TypeSafe separately for these quick choices. Charges may apply. [Decision setup and local dodging](../README.md#decision-and-local-dodging)

### 3. Add a bot and give it an instruction

1. Enter a single-player world, open your inventory, and click **+** to the left of the equipment slots to create or load a bot.
2. Click the bot’s portrait to open chat. You can keep chatting with your inventory closed. To test the connection, choose **Settings** → **Check connection**.
3. Click **Message…**, type “Follow me. Stay nearby when I stop, and follow again when I move.” Press Enter or click **Send**.
4. Walk a short distance on the surface and stop. You can see your instruction and the bot's reply in the panel, and watch the bot follow in the world. Drag the panel's title to move it. Click the percentage button to change opacity.

Once following works, try “Come down this cave with me and point out any chests” or “Clear the enemies near the cave entrance and come back to me.”

To play with an existing local character, choose **As AI** and confirm. Equipment and progress are saved back to that character. **Swarm** bots persist in this world only. When creating bots, you can match HP/MP or copy gear. Copying gear duplicates equipped items and hotbar weapons and tools.

### Install paths and upgrades

| System | Default manual mod folder for tModLoader 1.4.4 |
| --- | --- |
| Windows | `%USERPROFILE%\Documents\My Games\Terraria\tModLoader\Mods` |
| macOS | `~/Library/Application Support/Terraria/tModLoader/Mods` |
| Linux | `~/.local/share/Terraria/tModLoader/Mods`, or `$XDG_DATA_HOME/Terraria/tModLoader/Mods` |

Before updating, back up `Players` and `Worlds` in your save directory. Keep each `.plr` with its `.tplr`, and each `.wld` with its `.twld`. With a preview branch or a custom save directory, use the folder opened by the game. [tModLoader save directory guide](https://github.com/tModLoader/tModLoader/wiki/Basic-tModLoader-Usage-Guide#saves)

If you still see the old interface after reloading, check the TerraBlind version in **Manage Mods**. If you are also subscribed to an older Workshop release, unsubscribe from it in Steam and reload the manually installed build.

### Usage and data

- Codex signed in with ChatGPT draws on that account's Codex allowance. API usage follows the provider's model rates. The fast Decision service records its own usage. A single instruction can make several requests.
- In one roughly six-minute co-op playtest, the main agent logged about 588,000 input tokens, including 545,000 cached, and about 2,100 output tokens. The log also recorded 175 script Decision requests. Actual cost depends on the task, model and caching. Check the provider's usage page for your own totals.
- Model services can receive your bot instructions, relevant conversation and game data returned by tools, such as inventory and nearby terrain. In local Codex mode, the CLI on your computer makes the model requests. Check game logs for private messages or other personal information before sharing them.

### Play together

- **Give instructions.** Open your inventory and click a bot’s portrait to choose who to talk to. Try “Follow me into this cave and point out any chests we pass.”
- **Watch or take control.** Click the portrait to show shortcuts. The binoculars switch your view. The directional pad gives you manual control. Click the same icon again to switch back.
- **Teleport.** In single-player, click **Teleport** in the panel or click the bot on the map.
- **Continue next time.** Use the game's Save & Exit. The world saves the bot. After loading it again, select the bot and click **Resume** to continue a pending instruction.
- **Leave or dismiss.** Normal bots save their progress when they leave. Dismissing a Swarm bot drops its items.
- **Multiplayer.** Install the same version on the server and both clients. Start a separate client for the bot and configure its models. On the multiplayer character screen, switch its character to **AI** and join the server. On the human client, open the inventory, select that portrait and click **Bind**.

### If something stops working

- If the panel is missing or typing fails, check which TerraBlind and tModLoader versions are loaded and confirm that you reloaded mods.
- If an API setting is missing, the panel shows which field to fill in. If a task stops, read the latest message in the panel. For Codex startup errors, check the CLI path and sign-in. For API errors, check the key on 401, the base URL and model on 404, and the provider's usage and rate limits on 429.
- On Windows, if the game cannot find Codex, set **Codex executable path** to the full path to `codex.exe`. For an npm installation, you can also enter the full path to `codex.cmd`. TerraBlind looks for the native executable in that npm installation.
- When [reporting a problem](https://github.com/Reisenbug/TerraBlind/issues/new), include the versions, game mode, backend and enabled mods. Add the model name, the instruction that reproduced the issue and the lines around the error. Remove API keys and private messages before sharing. The main trace is `TerraBlindLogs/latest/jump_trace.log` in the tModLoader save directory.
