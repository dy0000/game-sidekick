# 我的世界 Java 版联机伙伴 · v0.2.0

Game Sidekick 通过 Mineflayer 让 1–3 名伙伴以普通玩家身份进入 Java 版世界，无需安装客户端或服务端 Mod。

1. 安装 Node.js 20.12 或更新版本。解压 `GameSidekick-Minecraft-v0.2.0.zip` 后，运行 Windows 的 `install.bat` 或 macOS / Linux 的 `bash install.sh`。从源码安装时，脚本在 `adapters/minecraft/installer/`。API Key 直接按回车即可跳过；自动化安装可用 `-NonInteractive`（PowerShell）或 `--non-interactive`（Bash）。
2. 在 Java 版暂停菜单选择「对局域网开放」，记下聊天栏里的端口；使用独立服务端时，填它的地址和端口（通常是 25565）。默认 `--auth offline` 适用于允许离线登录的受信任世界。服务器要求正版认证时，改用 `--auth microsoft`，为每名伙伴使用独立且获准加入的 Java 账号。游戏版本默认自动识别，必要时可用 `--version` 指定受支持的版本。
3. 在解压目录运行下面的命令，把端口和玩家名换成你的值。伙伴需要不同于房主的用户名；`--owner` 用于限定谁可以在游戏内发指令，也是跟随目标。

~~~bat
start-minecraft-sidekick.bat --host 127.0.0.1 --port 25565 --bots XiaoMai,XiaoShi --owner YourPlayer
~~~

macOS / Linux 用 `bash start-minecraft-sidekick.sh` 加相同参数；从源码可运行 `node adapters/minecraft/src/cli.js` 加相同参数。

想让 2–3 名 AI 伙伴在无房主（不传 `--owner`，或显式加 `--autonomous`）的情况下自主开荒协作，直接省略 `--owner` 即可：

~~~bat
start-minecraft-sidekick.bat --host 127.0.0.1 --port 25565 --bots XiaoMai,XiaoShi
~~~

无房主自主模式下，伙伴默认进入 `free` 自由协作，按背包与队友状态自动分工（砍树、合木板/工作台/木镐/木斧、挖矿、满包存箱），并由单协调器按固定冷却（默认 `--banter-interval 60`，单位秒；加 `--no-banter` 可关闭）触发「一问一答」分工搭话，严格防止互相接龙刷屏。

在游戏聊天栏输入 `!ai 状态`、`!ai XiaoMai mine iron 3` 或 `小石，合成 火把 8`。还可用 `砍树/chop`、`存箱/store`、`背包/bag`、`跟随/follow`、`自由/free`、`睡觉/sleep`、`暂停/pause`、`继续/resume` 和 `停止/stop`。原版服务器可能把 `/ai` 当成未知斜杠指令；此时使用 `!ai` 或直接叫伙伴名。游戏内未指定名字时由第一名在线伙伴响应；WebUI 或 MCP 有多名伙伴时需要指定。

| 权限 | 默认 | 用途 |
| --- | --- | --- |
| `gather` | 开 | 砍树和拾取掉落物 |
| `follow` | 开 | 跟随房主 |
| `sleep` | 开 | 夜晚或雷雨时找床 |
| `mine` | 开 | 挖石头和矿石 |
| `craft` | 开 | 合成所需物品 |
| `store` | 开 | 将物品存入附近箱子 |
| `combat` | 关 | 对付附近的敌对生物 |
| `build` | 关 | 放置火把、工作台或箱子 |

不填模型 Key 也能执行指令、吃东西避险并查看实时生命、饥饿和背包。要开启模型对话，可在 `~/.game-sidekick/minecraft/.env` 填写 `DEEPSEEK_API_KEY` 或 `OPENAI_API_KEY`，按需设置对应的 `*_BASE_URL`（远程服务用 HTTPS）；改完重启适配器。

本机装有 Python 3.10+ 时，可选用 `start-webui.bat` / `bash start-webui.sh` 打开控制台（源码运行 `python webui/server.py --game minecraft --open`），或运行 `start-voice` 启动语音。在实时联机页选择「我的世界 (Minecraft)」，可查看伙伴、控制采集、跟随、睡觉、挖矿、合成、存箱、战斗和建造权限，并生成 MCP 配置。人格与记忆页可浏览此配置目录下的 `memory.json`，也可选择 `local_json`、`http`、`hybrid` 或 `none`；更改适配器启动配置后需重启适配器。也可直接运行 `sdk/mcp/server.py`，在 MCP 配置的 `SIDEKICK_CONNECTION` 指向 `~/.game-sidekick/minecraft-sidekick.json`，使用实际绝对路径。关闭 WebUI 不会停止伙伴。

手动配置远程记忆服务时，把 `CoopMemoryProvider` 设为 `http`，并填写 `CoopMemoryEndpoint`。

卸载时先按 Ctrl+C 停止适配器，再运行 `uninstall.bat` 或 `bash uninstall.sh`。脚本删除 `~/.game-sidekick/minecraft-sidekick.json`，配置和记忆可选择保留；无交互模式默认保留，需显式加 `-Purge` 或 `--purge` 才删除。最后可删除解压目录。卸载不会改动 Minecraft 世界存档。
