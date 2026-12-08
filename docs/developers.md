[返回 README](../README.md) | [English README](../README.en.md)

# 开发者文档

这一页写给想用自己的 AI（Claude、Cursor、自写脚本）通过 `CoopBridge/v1` 接入运行中的游戏、扩展新游戏适配器，或从源码构建的开发者。玩家安装请看 [README](../README.md)。

当前已发布星露谷物语（Stardew Valley 1.6.15 + SMAPI 4.5.2+）、饥荒联机版（Don't Starve Together Lua Mod `v0.5.2`）和我的世界 Java 版（Minecraft Mineflayer `v0.2.1`）三个适配器，其他联机游戏可按 [architecture.md](architecture.md) 接入同一套协议。

## 设计原则

- **游戏原生状态是唯一真相源**：命令被接收不等于执行成功，产出、扣款、钓鱼、过夜结算都以游戏引擎里的真实状态为准。不依赖截图、OCR 或模拟键鼠。
- **离线也能干活**：不填 API Key、断网时，游戏内的规则引擎照常浇水、存箱、钓鱼和过夜；外部 AI 只是可选的上层。
- **只监听本机**：所有接口都在 `127.0.0.1` 上，用 Bearer Token 鉴权。

更完整的分层设计见 [architecture.md](architecture.md)。

## 让 AI 接入：MCP（零代码）

在任意支持 MCP 的客户端（Claude Desktop、Cursor、Windsurf、AstrBot 等）里加入 [mcp.example.json](../mcp.example.json) 的配置，把路径换成你本机的仓库或发布包路径：

```json
{
  "mcpServers": {
    "game-sidekick": {
      "command": "python",
      "args": ["path/to/game-sidekick/sdk/mcp/server.py"]
    }
  }
}
```

MCP Server 只用 Python 标准库，不需要 `pip install`。它默认读取 `~/.game-sidekick/stardew-valley.json`。设置 `SIDEKICK_GAME` 为 `dont-starve-together` 或 `minecraft` 可选择对应的游戏连接文件（Minecraft 为 `~/.game-sidekick/minecraft-sidekick.json`）；`SIDEKICK_CONNECTION` 可直接指定文件路径。MCP 提供 8 个工具：

| 工具 | 用途 |
| --- | --- |
| `sidekick_capabilities` | 协议版本、游戏、当前角色（房主或伙伴）和支持的操作 |
| `sidekick_observe` | 游戏原生状态快照：时钟、房主、在线 AI 伙伴、台账 |
| `sidekick_tools` | 按房主当前权限过滤后的可用工具列表 |
| `sidekick_events` | 增量事件流（里程碑、高光、告警、伙伴聊天、上线、指令回执、模型用量） |
| `sidekick_advise` | 给 AI 伙伴发一条高优先级的自然语言建议 |
| `sidekick_chat` | 在游戏里和伙伴对话，或让它记住、忘掉一件事 |
| `sidekick_control` | 暂停、恢复、设目标、改权限、改预算 |
| `sidekick_receipt` | 按 `command_id` 查询指令回执 |

如果你让 Claude、Cursor 等 AI 帮你接，直接把 [llms.txt](../llms.txt) 交给它，里面是一页给 AI 读的接入说明和安全规则。

## Python SDK

[sdk/python/game_sidekick.py](../sdk/python/game_sidekick.py) 同样零第三方依赖：

```python
from sdk.python.game_sidekick import SidekickClient

client = SidekickClient.auto_discover()     # 读取 ~/.game-sidekick/stardew-valley.json
print(client.observe())                     # 真实游戏时钟、房主和在线 AI 伙伴状态
client.advise("今天先浇完水，再去森林钓鱼")    # 高优先级建议，自动带幂等 command_id
client.chat("昨天干了什么？")                 # 游戏内对话
```

命令行：`python sdk/python/game_sidekick.py observe`，或使用 `--game minecraft` / `--game dont-starve-together` 选择其他游戏。

## CoopBridge/v1 HTTP 接口

星露谷由 `Mods/AgentBridge` 提供（默认 `18765`），Minecraft 由适配器提供（默认 `17925`），饥荒由本地 Hub 在 `/adapters/dont-starve-together` 下提供（默认 `6199`）。安装时生成 Token 并写入连接文件。完整 Schema 见 [protocol/coop-bridge-v1.schema.json](../protocol/coop-bridge-v1.schema.json)。

| 方法与路径 | 说明 |
| --- | --- |
| `GET /coop/v1/capabilities` | 协议版本、`game_id`、角色（`coop_host` 或 `coop_partner`）、支持的操作 |
| `GET /coop/v1/observe` | 原生状态快照（`session_id`、`run_identity`、`live_state.clock/host/peers`、`game_data`） |
| `GET /coop/v1/tools` | 按房主实时权限矩阵过滤后的工具列表 |
| `POST /coop/v1/control` | 幂等控制（必填 `session_id`、`command_id`、`op`）。各适配器支持的操作见 `capabilities.control_ops` |
| `GET /coop/v1/receipts/{command_id}` | HTTP 200：当前命令回执，或 `{"protocol":"coop-bridge/v1","command_id":"…","unknown":true}` |
| `POST /coop/v1/chat` | 游戏内聊天（必填 `command_id`；`mode`：`chat`、`advice`、`remember`、`forget`） |
| `GET /coop/v1/events?after=<seq>&limit=50` | 增量事件 |

给外部 AI 的规则：不要把排队中的命令当成已完成，要用 observe 或 events 核实；超时的写命令先查回执；同一会话内重试同一操作要沿用原来的 `command_id`；历史记忆不能当成当前状态；不要把 `.env` 或 Token 写进提示词、聊天或日志。

控制操作见 [Schema](../protocol/coop-bridge-v1.schema.json)：核心操作为 `pause, resume, set_goal, advise, set_perms, set_budget`，扩展为 `summon, dismiss, stop_all, set_auto_summon, set_play_along`。未实现的操作返回 `unsupported_op`；控制和聊天缺少 `command_id` 时返回 HTTP 400 `command_id_required`。

## 可插拔记忆（memory-provider/v1）

各游戏默认使用本地 JSON。想接 SQLite、Mem0、Qdrant 或自己的记忆服务，在对应游戏的 `config.json` 里改：

```json
{
  "CoopMemoryProvider": "hybrid",
  "CoopMemoryEndpoint": "http://127.0.0.1:6191"
}
```

`CoopMemoryProvider` 可选 `local_json`（默认）、`hybrid`（本地落盘并异步镜像到外部服务，接外部服务推荐用这个）、`http`、`none`。外部服务需要实现 4 个本机 POST 接口：`/memory/v1/note`、`/memory/v1/recall`、`/memory/v1/resolve`、`/memory/v1/forget`，Schema 见 [protocol/memory-provider-v1.schema.json](../protocol/memory-provider-v1.schema.json)。

零依赖的 SQLite 参考实现在 [examples/memory-provider-python](../examples/memory-provider-python)，记忆桶、命名空间和 C# 接口 `ISidekickMemory` 的说明见 [pluggable-memory.md](pluggable-memory.md)。

## 网页控制台

[webui/](../webui) 是纯 Python 标准库的本机控制台（`python webui/server.py --port 6199 --open`，只监听 `127.0.0.1`），可以配置模型和 Key、编辑人格和记忆、实时控制在线伙伴、生成本机的 MCP 配置。语音守护进程是 `webui/voice_daemon.py`。说明见 [webui/README.md](../webui/README.md)。

## 架构

`hub/` 提供推送桥、LLM 调用和记忆；DST 的权限、人设、提示词和文案在 `hub/games/dont_starve_together.py`。使用 `python -m hub --game dont-starve-together` 可以只运行后端；WebUI 和独立 Hub 共用同一组路由。WebUI 游戏配置集中在 `webui/games.py`，前端从 `GET /api/games` 读取元数据。HTML、CSS 和 ES 模块可直接从 Python 服务加载，无需构建。

DST Lua 的离线解析、订单执行、同步快照及跨分片中继在 `scripts/sidekick/` 下分开维护（位于模组目录内）。Minecraft 的权限、命令、规划、记忆和动作执行分别在 `adapters/minecraft/src/` 对应模块里。

```mermaid
flowchart TB
    subgraph AI["任意 AI 宿主 / 外部中枢（可选）"]
        MCPHost["Claude / Cursor / AstrBot<br/>(MCP stdio)"]
        PyAgent["自定义 Python / Node Agent<br/>(SidekickClient SDK)"]
        MemSvc["可插拔记忆服务 (memory-provider/v1)<br/>SQLite / Mem0 / Qdrant / 自定义"]
    end

    subgraph Protocols["开放协议（127.0.0.1 + Bearer Token）"]
        CB["CoopBridge/v1<br/>observe · tools · control · receipts · chat · events"]
        MP["memory-provider/v1<br/>note · recall · resolve · forget"]
    end

    subgraph Adapters["游戏适配器（游戏内执行 + 安全护栏 + 离线规则）"]
        SDV["已发布：Stardew Valley<br/>Together + AgentBridge (C# / SMAPI)"]
        DST["已发布：Don't Starve Together<br/>Lua Mod"]
        MC["已发布：Minecraft Java<br/>Mineflayer Adapter (Node.js)"]
        Future["开放扩展：Terraria / ..."]
    end

    MCPHost --> CB
    PyAgent --> CB
    MemSvc <--> MP
    CB <--> SDV
    MP <--> SDV
    CB <--> Hub["Shared push Hub"]
    MP <--> Hub
    DST -->|sync / ACK| Hub
    CB <--> MC
    MP <--> MC
    CB -.-> Future
    MP -.-> Future
```

## 仓库目录

```text
game-sidekick/
├── llms.txt                     # 给 AI Agent 读的一页接入说明
├── mcp.example.json             # MCP 配置模板
├── webui/                       # 本机网页控制台与语音守护进程（Python 标准库）
├── sdk/
│   ├── python/game_sidekick.py  # Python SDK 与命令行
│   └── mcp/server.py            # MCP stdio Server
├── protocol/                    # CoopBridge/v1 与 memory-provider/v1 的 JSON Schema
├── examples/
│   └── memory-provider-python/  # SQLite 记忆参考服务与单测
├── scripts/
│   └── build-release.ps1        # 打包玩家用的 Release 压缩包
├── docs/
│   ├── developers.md            # 本页
│   ├── architecture.md          # 分层架构与接入新游戏的清单
│   ├── pluggable-memory.md      # 可插拔记忆
│   ├── stardew-coop-guide.md    # 玩家玩法说明（也作为压缩包里的「使用说明.md」）
│   └── media/                   # README 用的录屏和截图
├── .github/                     # CI 与 Issue 模板
└── adapters/
    └── stardew-valley/
        ├── mod/Together/        # 主 Mod：AI 伙伴、F8 面板、记忆、联机逻辑
        ├── mod/AgentBridge/     # CoopBridge/v1 本机 HTTP 接口
        ├── installer/           # install / uninstall（.bat、.ps1、.sh）
        ├── examples/            # 默认 config.json 模板
        ├── tests/               # 离线领域检查（不需要游戏）
        └── scripts/             # 真机联机验证脚本
```

## 从源码构建与测试

需要 .NET 8 SDK 和 Python 3（CI 用 3.11）。CI（[.github/workflows/ci.yml](../.github/workflows/ci.yml)）跑的就是下面这些命令：

```bash
# Python：Hub、WebUI、SDK / MCP、记忆参考服务的单测
python -m unittest discover -s hub -v
python -m unittest discover -s webui -v
python -m unittest discover -s sdk -v
python -m unittest discover -s examples/memory-provider-python -v
python scripts/check_versions.py
node --test adapters/minecraft/tests/*.test.js
lua5.1 adapters/dont-starve-together/tests/run.lua

# 星露谷适配器 200 多项离线领域检查（不需要游戏）
DOTNET_ROLL_FORWARD=Major dotnet run --project adapters/stardew-valley/tests/Together.DomainChecks.csproj
```

编译 Mod 需要本机装有星露谷（ModBuildConfig 会自动找游戏目录）。加上 `-p:EnableModDeploy=false` 可以避免把 DLL 直接复制进游戏的 `Mods` 文件夹：

```bash
dotnet build adapters/stardew-valley/mod/Together/Together.csproj -c Release -p:EnableModDeploy=false -p:EnableModZip=false
```

打包玩家用的压缩包（轻量版；传入 `-SmapiZip` 时同时生成含 SMAPI 的完整版）：

```powershell
powershell -File scripts/build-release.ps1 -Game stardew-valley -GamePath "C:\Program Files (x86)\Steam\steamapps\common\Stardew Valley"
powershell -File scripts/build-release.ps1 -Game dont-starve-together
powershell -File scripts/build-release.ps1 -Game minecraft
```

共享测试数据见 [protocol/fixtures](../protocol/fixtures)。DST 隔离真机场景的参数与列表见 [场景 README](../scripts/dst-scenarios/README.md)。在 Windows 上可用 `python adapters/dont-starve-together/tests/run_lua_tests.py` 通过已安装的 Lupa 运行 Lua 单测。对已运行的适配器，可用 `python protocol/conformance/run.py --connection <文件>` 检查 CoopBridge/v1 协议。

仓库里不要提交 `.dll`、`.exe`、`.pdb` 或 `.env` 文件，CI 会检查。

## 反馈问题

请用 [Bug 反馈模板](https://github.com/dy0000/game-sidekick/issues/new/choose)，并附上 SMAPI 日志（`%APPDATA%\StardewValley\ErrorLogs\SMAPI-latest.txt`，可上传到 [smapi.io/log](https://smapi.io/log)）。
