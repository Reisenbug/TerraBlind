# 双客户端回归

MPProbe 是单独的本机测试模组。它给 Koishi 的第一个物品栏放一把铜斧，会写人物存档，也会把对话写进 trace.log。只用存档副本。服务器只加载 TerraBlind，两个客户端还要加载 MPProbe。

## 准备

1. 单独建测试目录，把 MPProbe.cs.txt 复制为 ModSources/MPProbe/MPProbe.cs，同目录的 build.txt 使用下方内容。用同一份 TerraBlind.tmod 构建测试模组并部署给两端。

   ```text
   author = test
   version = 0.1
   side = Client
   modReferences = TerraBlind
   ```

2. 每个进程使用独立的 `-nosteam -tmlsavedirectory <目录>`。服务端用 `-server -ip 127.0.0.1 -port 19139 -noupnp -maxplayers 2 -world <世界副本路径>`。客户端用 `-port 19139` 和各自独立的 `-tbhttpport`。单人对照另用一份 Worlds/11-video.wld 及其 .twld。
3. 在各客户端目录创建空文件 probe-only。使用已经初始化且与版本匹配的 config.json，启动前确认 VolumeMusic、VolumeSound、VolumeAmbient 均为 0，AutoPause 为 false。用英文 UI，窗口 1100 × 720，LightingMode 和 FrameSkipMode 均为 1。两端都关掉全局 AiClient，开启 Agent 并配置可用的后端。发消息会产生真实请求。
4. 先启动 TB_MP_ROLE=owner 的客户端，Players 放 Youmu 的 .plr 和 .tplr 副本。再启动 TB_MP_ROLE=bot 的客户端，放 Koishi 的副本。检查标准输出中的 Probe volume 0/0/0 和 Probe role。对照组用 TB_MP_ROLE=solo，并放两个人物。

## 操作与核对

一次向 owner 或 solo 存档目录的 ui.txt 写入一行，等它被消费，检查 trace.log 的 UI 或 FAIL 记录并等界面更新。可用 `capture name` 保存原始 RGBA 帧，尺寸以 Probe image 为准。

- 联机依次用 `inventory`、`head`、`binding`，检查 bot 的 owner 变为 Youmu 的玩家编号。用 `draft Chop down one nearby tree, pick up the wood, then follow me. Tell me how much wood you got.` 和 `sendButton`。核对 bot 的 jump_trace.log 中 trees_felled、gained 和后续 follow_teammate，再与 owner 看到的回复比较。
- 用 `right 180` 移动 Youmu，发追问，再次移动。对照两份 trace.log 的位置和回复。再点 `binding` 应恢复 owner=-1。重新绑定后断开 owner 也应释放绑定，重连须能用头像重新绑定。
- 单人依次用 `inventory`、`plus`、`button As AI`、`button Join as AI`、`head`。发送跟随请求，移动后用 `remove`、`button Save & leave`。核对两份人物文件后重新加入。

探针触发角色行与面板的真实控件事件，程序选择存档并直连回环地址。文字通过输入框 SetText 填入，移动通过改变本地玩家速度模拟。它不验证系统输入、鼠标命中、Steam 邀请或跨机器网络延迟。
