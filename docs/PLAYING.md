# Play Terraria with a bot teammate · 带 Bot 一起玩

[中文](#中文) · [English](#english)

## 中文

### 安装和第一次发指令

1. 在 [GitHub Releases](https://github.com/Reisenbug/TerraBlind/releases) 选择与你的 tModLoader 版本匹配的 `TerraBlind.tmod`。本页介绍新版 Bot 面板。公开的 [2.0 Alpha 1](https://github.com/Reisenbug/TerraBlind/releases/tag/v2.0.0-alpha.1) 使用游戏聊天框的 `/tb`。
2. 在 tModLoader 主菜单打开 **创意工坊 → 管理模组 → 打开模组文件夹（Open Mods Folders）**。把文件放进保存目录下的 `Mods`，启用 TerraBlind，然后重新加载模组。如果同时打开了创意工坊目录，使用名称为 `Mods` 的那个目录。
3. 在模组配置中选一种后端。本机 Codex 需要安装并登录 Codex CLI。使用 API 时关闭「使用 Codex 后端」，填写支持工具调用的 Key、Base URL 和模型。比如 DeepSeek 可填写 `https://api.deepseek.com` 和 `deepseek-flash`。战斗快速决策的服务另行配置，见[项目首页](../README.md#jev-如何参与战斗)。
4. 进入单人世界，打开背包，点装备栏左侧的 **+** 创建或载入 Bot。点头像打开聊天面板。关掉背包后仍可聊天。需要测试连接时，点 **设置** → **检查连接**。在 **Message…** 输入「跟我走，我停下时就在附近等我」，按 Enter 或点 **Send**。走几步再停下来观察。

### 安装目录和升级

| 系统 | tModLoader 1.4.4 默认的手动安装目录 |
| --- | --- |
| Windows | `%USERPROFILE%\Documents\My Games\Terraria\tModLoader\Mods` |
| macOS | `~/Library/Application Support/Terraria/tModLoader/Mods` |
| Linux | `~/.local/share/Terraria/tModLoader/Mods`，或 `$XDG_DATA_HOME/Terraria/tModLoader/Mods` |

升级前备份保存目录里的 `Players` 和 `Worlds`。人物文件 `.plr` 和 `.tplr` 一起保留，世界文件 `.wld` 和 `.twld` 一起保留。预览分支或自定义保存目录以当前游戏打开的文件夹为准。[tModLoader 保存目录说明](https://github.com/tModLoader/tModLoader/wiki/Basic-tModLoader-Usage-Guide#saves)

如果重载后还是旧界面，先在「管理模组」核对 TerraBlind 的版本。若同时订阅了旧版创意工坊条目，先在 Steam 取消旧订阅，再重载手动安装的版本。

### 费用和发送的数据

- 模型用量计入你配置的服务账户。一条游戏指令可能触发多次模型请求。战斗等功能用到的快速决策服务有自己的用量。费用和额度以对应服务的账户页面为准。
- 模型服务会收到 Bot 的指令、相关对话和工具返回的游戏信息，例如背包与附近地形。本机 Codex 由本机 CLI 发起模型请求。分享游戏日志前，先检查其中是否含有你的对话或其他私人信息。

### 一起玩

- **发指令**。直接说你希望它干什么。多个 Bot 可用面板顶部 **‹ / ›** 切换。任务示例是「下这个洞，沿途标一下箱子，等我一起开」。
- **镜头和接管**。**Camera** 只切镜头。要接手一段操作时，先点 **Pause**，再用 **Control** 切换到 Bot 的键鼠和背包。用 **Watch** 退出手动接管，再点 **Resume** 把任务交回。**My View** 回到自己视角。**Stop** 会停下并清除这个 Bot 的待续指令。
- **传送**。单人模式下，从面板选择 **Teleport to Bot**，或者在地图上点 Bot 头像。
- **下次继续**。用游戏的「保存并退出」。Bot 随世界保存。回来后选中 Bot，点 **Resume** 恢复待续指令。
- **移除**。**Remove** 会让你选择掉落或销毁物品。要拿回 Bot 的装备、背包和个人储物，选 **Drop items**。
- **联机**。服务器、玩家客户端和 AI 客户端都要加载同一版 TerraBlind。只在负责 Bot 的客户端启用 **AI Client** 并配置模型后端，让该角色加入服务器。在玩家端打开 **AI**，选中该角色并点 **Bind**。未绑定的 Bot 可由在线玩家认领，所有者断线后 Bot 会停止并释放绑定。

### 卡住时

- 面板打不开或字打不进去，先核对游戏里加载的 TerraBlind 和 tModLoader 版本，再确认已经重新加载模组。
- API 配置缺项时，面板会提示要补哪一项。Bot 显示任务停止时，先看面板里的最后一条消息。Codex 启动失败时核对 CLI 登录和路径。API 的 401 通常要检查 Key，404 要检查 Base URL 和模型，429 要查看服务商的用量及频率限制。
- Windows 上，若游戏找不到已安装的 Codex，请在「Codex 可执行文件路径」中填 `codex.exe` 的完整路径。使用 npm 安装时，也可以填写对应的 `codex.cmd` 完整路径，TerraBlind 会查找该 npm 安装的原生程序。
- [提交问题](https://github.com/Reisenbug/TerraBlind/issues/new)时，点面板里的 **复制信息（Copy info）**，贴上版本、模式、后端和启用的模组。再附上模型名、一句复现指令和错误附近的日志。先删掉 API Key 和私人对话。主日志在 tModLoader 保存目录的 `TerraBlindLogs/latest/jump_trace.log`。

## English

### Install and send your first instruction

1. Get `TerraBlind.tmod` for your tModLoader version from [GitHub Releases](https://github.com/Reisenbug/TerraBlind/releases). This guide covers the newer bot panel. The published [2.0 Alpha 1](https://github.com/Reisenbug/TerraBlind/releases/tag/v2.0.0-alpha.1) uses `/tb` in regular game chat.
2. From the tModLoader main menu, choose **Workshop → Manage Mods → Open Mods Folders**. Put the file in the `Mods` folder in your save directory, enable TerraBlind, and reload mods. If the Workshop folder also opens, use the folder named `Mods`.
3. Choose a backend in the mod config. Local Codex requires an installed and signed-in Codex CLI. For an API backend, turn off **Use Codex backend**, then enter the key, base URL and a model that supports tool calls. For example, use `https://api.deepseek.com` and `deepseek-flash` for DeepSeek. Fast combat decisions use a separate service described in the [project README](../README.md#jev-driven-combat).
4. Enter a single-player world, open your inventory, and click **+** to the left of the equipment slots to create or load a bot. Click its portrait to open chat. You can keep chatting with your inventory closed. To test the connection, choose **Settings** → **Check connection**. In **Message…**, type “Follow me, and stay nearby when I stop.” Press Enter or click **Send**, walk a short distance, then stop to see how the bot follows.

### Install paths and upgrades

| System | Default manual mod folder for tModLoader 1.4.4 |
| --- | --- |
| Windows | `%USERPROFILE%\Documents\My Games\Terraria\tModLoader\Mods` |
| macOS | `~/Library/Application Support/Terraria/tModLoader/Mods` |
| Linux | `~/.local/share/Terraria/tModLoader/Mods`, or `$XDG_DATA_HOME/Terraria/tModLoader/Mods` |

Before updating, back up `Players` and `Worlds` in your save directory. Keep each `.plr` with its `.tplr`, and each `.wld` with its `.twld`. With a preview branch or a custom save directory, use the folder opened by the game. [tModLoader save directory guide](https://github.com/tModLoader/tModLoader/wiki/Basic-tModLoader-Usage-Guide#saves)

If you still see the old interface after reloading, check the TerraBlind version in **Manage Mods**. If you are also subscribed to an older Workshop release, unsubscribe from it in Steam and reload the manually installed build.

### Usage and data

- Model usage goes to the service account you configure. A single in-game instruction can make several model requests. The separate decision service used for features such as combat has its own usage. Check each service's account page for pricing and limits.
- Model services can receive your bot instructions, relevant conversation and game data returned by tools, such as inventory and nearby terrain. In local Codex mode, the CLI on your computer makes the model requests. Check game logs for private messages or other personal information before sharing them.

### Play together

- **Give instructions.** Tell the bot what you want in your own words. Use **‹ / ›** to choose a bot when there are several. Try “Follow me into this cave and point out any chests we pass.”
- **Watch or take control.** **Camera** switches the view. To handle something yourself, click **Pause**, then use **Control** to take over the bot's keyboard, mouse and inventory. Use **Watch** to end manual control and **Resume** to hand the task back. **My View** returns to your own view. **Stop** ends the task and clears this bot's pending instructions.
- **Teleport.** In single-player, click **Teleport to Bot** or click the bot icon on the map.
- **Continue next time.** Use the game's Save & Exit. The world saves the bot. After loading it again, select the bot and click **Resume** to continue a pending instruction.
- **Remove a bot.** **Remove** asks whether to drop or destroy its items. Choose **Drop items** to recover gear, inventory and personal storage.
- **Multiplayer.** Load the same TerraBlind version on the server, player client, and AI client. Enable **AI Client** and configure the model backend on the client running the bot, then join the server with that character. On the player client, open **AI**, select the character and click **Bind**. Connected players can claim an unbound bot. The bot stops and releases the binding when its owner disconnects.

### If something stops working

- If the panel is missing or typing fails, check which TerraBlind and tModLoader versions are loaded and confirm that you reloaded mods.
- If an API setting is missing, the panel shows which field to fill in. If a task stops, read the latest message in the panel. For Codex startup errors, check the CLI path and sign-in. For API errors, check the key on 401, the base URL and model on 404, and the provider's usage and rate limits on 429.
- On Windows, if the game cannot find Codex, set **Codex executable path** to the full path to `codex.exe`. For an npm installation, you can also enter the full path to `codex.cmd`. TerraBlind looks for the native executable in that npm installation.
- When [reporting a problem](https://github.com/Reisenbug/TerraBlind/issues/new), use **Copy info** in the panel for versions, game mode, backend and enabled mods. Add the model name, the instruction that reproduced the issue and the lines around the error. Remove API keys and private messages before sharing. The main trace is `TerraBlindLogs/latest/jump_trace.log` in the tModLoader save directory.
