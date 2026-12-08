<div align="center">

简体中文 | [English](README.en.md)

# Game Sidekick

**多游戏原生联机 AI 伙伴框架与开放协议。**

多游戏适配器 · `CoopBridge/v1` 协议 · 可插拔记忆 · 零依赖 MCP / SDK / WebUI

[![Release](https://img.shields.io/github/v/release/dy0000/game-sidekick)](https://github.com/dy0000/game-sidekick/releases)
[![CI](https://github.com/dy0000/game-sidekick/actions/workflows/ci.yml/badge.svg)](https://github.com/dy0000/game-sidekick/actions/workflows/ci.yml)
[![Protocol](https://img.shields.io/badge/Protocol-CoopBridge%2Fv1-2E8B57)](protocol/coop-bridge-v1.schema.json)
[![MCP](https://img.shields.io/badge/MCP-8%20Tools-7437B8)](sdk/mcp/server.py)
[![License](https://img.shields.io/badge/License-MIT-blue)](LICENSE)

[支持的游戏](#支持的游戏) · [快速开始](#快速开始) · [接入你的 AI](#接入你的-ai) · [架构](#架构) · [开发与文档](#开发与文档) · [官网](https://sidekick.kotenbujp.com/)

</div>

**Game Sidekick** 是一个开源的多游戏原生联机 AI 伙伴框架。通过为不同游戏编写轻量的本地适配器（Adapter），AI 伙伴可以直接以游戏原生联机角色进入多人房间，和玩家分工协作、聊天并跨日记住约定。

项目通过本机开放协议（`CoopBridge/v1` 与 `memory-provider/v1`）将游戏引擎和上层 AI 解耦：不依赖截图、OCR 或桌面键鼠模拟；不填 API Key 时也能靠内置本地规则离线协作，接入大模型或外部 MCP 客户端后即可自由对话和灵活规划。

![星露谷物语适配器实机演示](docs/media/demo-3ai-farm.gif)

*首个稳定适配器（星露谷物语）实机录屏：多 AI 伙伴在联机房间内分工协作，并通过游戏原生聊天框实时对话。*

## 能做什么

| 能力 | 支持内容 |
| --- | --- |
| 多游戏适配 | 统一 `CoopBridge/v1` 协议解耦游戏与 AI；新游戏只需实现薄适配器，即可复用 WebUI、语音、记忆、SDK 与 MCP |
| 原生联机协作 | 通过游戏原生联机机制进房干活、同行与聊天；所有产出与消耗均经引擎真实状态和幂等回执核验 |
| 离线规则 + 任意模型 | 无 API Key 时靠本地规则引擎正常协作；可选接 DeepSeek、OpenAI、硅基流动、本地 Ollama 及任意 OpenAI Chat / Responses 兼容接口 |
| 房主权限与护栏 | 细粒度权限矩阵、每日花费上限、危险状态撤退；高风险权限默认关闭，房主可随时热切或暂停 |
| 可插拔跨日记忆 | 默认本地 JSON，也可通过 `memory-provider/v1` 接入 SQLite、Mem0、Qdrant 或自定义记忆服务，与实时状态严格隔离 |
| 零依赖工具生态 | 纯 Python 标准库（零 `pip install`），自带本机 WebUI、常驻语音连麦守护进程、Python SDK 与 8 个 MCP 工具 |

## 支持的游戏

| 游戏 | 适配器 | 状态 | 说明 |
| --- | --- | --- | --- |
| **星露谷物语 (Stardew Valley)** | [`adapters/stardew-valley`](adapters/stardew-valley) | 已发布 (`v0.9.0`) | C# / SMAPI 4.5.2+（游戏 1.6.15），支持 1–3 名 AI 农工、F8 面板、跨日记忆；[使用与安装指南](docs/stardew-coop-guide.md) |
| **饥荒联机版 (Don't Starve Together)** | [`adapters/dont-starve-together`](adapters/dont-starve-together) | 已发布 (`v0.5.2`) | 无需双开客户端的 Lua 服务器 Mod，支持 1–4 名 AI 伙伴自主分工与限频搭话、地表/洞穴跨分片、F8 面板与可选本地 Hub/WebUI；[使用与安装指南](docs/dst-coop-guide.md) |
| **我的世界 (Minecraft Java)** | [`adapters/minecraft`](adapters/minecraft) | 已发布 (`v0.2.1`) | 无需游戏 Mod 的 Node.js / Mineflayer 联机伙伴，支持局域网与专服、1–3 名 AI 自主开荒协作与限频搭话、协同软锁与原生 `CoopBridge/v1`；[使用与安装指南](docs/minecraft-coop-guide.md) |
| **更多联机游戏** | — | 开放扩展 | Terraria 等联机游戏实现 `CoopBridge/v1` 即可接入，见 [架构与接入清单](docs/architecture.md) |

## 快速开始

以当前已发布的**星露谷物语适配器**为例（需正版星露谷 1.6.15，建议 Windows 与 8 GB 以上内存，包内同时提供 macOS / Linux 脚本）：

### 1. 下载与安装

前往 [Releases](https://github.com/dy0000/game-sidekick/releases) 或 [项目官网](https://sidekick.kotenbujp.com/) 下载压缩包并解压：
- 没装过 SMAPI：选 **完整版（含 SMAPI）**，安装脚本会自动配置官方 SMAPI 4.5.2。
- 已装 SMAPI 4.5.2+：选 **轻量版**（约 2 MB）。

关闭游戏后双击 `install.bat`（macOS / Linux 运行 `bash install.sh`）。最后提示输入 API Key 时可直接回车跳过，先用离线规则体验。

### 2. 启动联机

通过 SMAPI 启动游戏，进入「合作 → 主持」打开含至少 1 间空小屋的联机存档，AI 伙伴会自动进房。游戏内按 **`F8`** 可开关权限、设花费上限或召唤更多伙伴。

### 3. （可选）WebUI 与语音连麦

本机有 [Python 3](https://www.python.org/downloads/) 即可直接运行（无需 `pip install`）：
- 双击 `start-webui.bat`（`bash start-webui.sh`）：打开 `http://127.0.0.1:6199` 切换模型、捏性格、管理记忆与实时控制。
- 双击 `start-voice.bat`（`bash start-voice.sh`）：后台常驻语音连麦，游戏内按住 **`F9`** 说话或开启免提模式。

完整玩法、`/ai` 聊天指令、常见问题与一键卸载（`uninstall.bat` / `uninstall.sh`）见 [docs/stardew-coop-guide.md](docs/stardew-coop-guide.md)。

### 饥荒联机版适配器（`v0.5.2`）

1. 前往 [Releases](https://github.com/dy0000/game-sidekick/releases) 下载 `GameSidekick-DST-v0.5.2.zip` 并解压，双击 `install.bat`（macOS / Linux 运行 `bash install.sh`），自动安装到 `mods/game-sidekick-dst`（API Key 可留空离线游玩）。
2. 启动《饥荒联机版》，在世界的 **「服务器模组」** 中启用 **`Game Sidekick · 饥荒 AI 好伙伴`**；进房后伙伴会自动出现，无需双开客户端。
3. 按 **`F8`** 管理伙伴与权限、按 **`Y`** 直接喊伙伴名字或用 `/ai` 下令；接入大模型与语音可运行 `start-webui.bat` / `start-companion.bat` / `start-voice.bat`。

完整指令、跨洞穴分片说明与一键卸载见 [docs/dst-coop-guide.md](docs/dst-coop-guide.md)。

### 我的世界 Java 版适配器（`v0.2.1`）

1. 确认已安装 [Node.js 20.12+](https://nodejs.org/)，下载解压 `GameSidekick-Minecraft-v0.2.1.zip`（或进入 `adapters/minecraft`）后运行 `install.bat`（macOS / Linux 运行 `bash install.sh`），自动安装纯 JS 依赖（API Key 可留空离线游玩）。
2. 在《我的世界》Java 版打开「对局域网开放」或本地离线验证专服，运行 `start-minecraft-sidekick.bat --host 127.0.0.1 --port <端口> --owner <你的ID>`，AI 伙伴即直接加入房间，无需装任何 MC 模组。
3. 在游戏聊天栏输入 `小麦 跟我走` 或 `!ai chop 8` 指挥，也可运行 `start-webui.bat` / `start-voice.bat` 通过 WebUI、语音或 MCP 控制。

完整指令、权限说明与一键卸载见 [docs/minecraft-coop-guide.md](docs/minecraft-coop-guide.md)。

## 接入你的 AI

### MCP（零代码）

将 [`mcp.example.json`](mcp.example.json) 中的配置加入任意支持本机 stdio MCP 的客户端（Claude Desktop、Cursor、Windsurf、AstrBot、Codex 等）：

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

服务会自动读取 `~/.game-sidekick/<game>.json`（Minecraft 为 `minecraft-sidekick.json`）（或环境变量 `SIDEKICK_CONNECTION`），提供 8 个工具：`sidekick_capabilities`、`sidekick_observe`、`sidekick_tools`、`sidekick_events`、`sidekick_advise`、`sidekick_chat`、`sidekick_control`、`sidekick_receipt`。

要让 AI 自动理解接入方式与安全规则，直接把 [`llms.txt`](llms.txt) 交给它即可。

### Python SDK

```python
from sdk.python.game_sidekick import SidekickClient

client = SidekickClient.auto_discover()
state = client.observe()
client.advise("今天先浇完水，再去森林钓鱼")
client.chat("昨天干了什么？")
```

### 可插拔记忆（`memory-provider/v1`）

参考零依赖 SQLite 示例 [`examples/memory-provider-python`](examples/memory-provider-python) 与 [docs/pluggable-memory.md](docs/pluggable-memory.md)，将自己的记忆后端接入任意适配器。

## 架构

```mermaid
flowchart TB
    subgraph Clients["外部 AI / 控制端（可选）"]
        MCP["Claude / Cursor / AstrBot / Codex<br/>(MCP stdio)"]
        SDK["Python SDK / 自定义 Agent"]
        WebUI["本机 WebUI & 语音守护<br/>(127.0.0.1:6199)"]
        MemSvc["外部记忆服务 (memory-provider/v1)<br/>SQLite / Mem0 / Qdrant"]
    end

    subgraph Protocols["本机开放协议（127.0.0.1 + Bearer Token）"]
        CB["CoopBridge/v1<br/>observe · tools · control · receipts · chat · events"]
        MP["memory-provider/v1<br/>note · recall · resolve · forget"]
    end

    subgraph Adapters["游戏适配器（原生执行 · 安全护栏 · 离线规则）"]
        SDV["Stardew Valley<br/>Together + AgentBridge (C# / SMAPI)"]
        DST["Don't Starve Together<br/>Lua Mod"]
        MC["Minecraft Java<br/>Mineflayer Adapter (Node.js)"]
        More["Terraria / ..."]
    end

    MCP --> CB
    SDK --> CB
    WebUI --> CB
    MemSvc <--> MP
    CB <--> SDV
    MP <--> SDV
    CB <--> Hub["Local push Hub"]
    MP <--> Hub
    DST -->|sync / ACK| Hub
    CB <--> MC
    MP <--> MC
    CB -.-> More
```

饥荒的 Lua 模组向本机 Hub 同步。WebUI 默认托管该 Hub；如只需后端，可在仓库或发行包根目录运行 `python -m hub --game dont-starve-together`。

## 开发与文档

```text
game-sidekick/
├─ adapters/stardew-valley/    # 星露谷物语适配器（Mod 源码、安装/卸载器、领域测试、联测脚本）
├─ adapters/dont-starve-together/ # 饥荒联机版适配器（Lua 服务器 Mod、跨平台安装/卸载器）
├─ adapters/minecraft/         # 我的世界 Java 版适配器（Mineflayer、CoopBridge/v1、单测与安装器）
├─ hub/                        # 多游戏共享本地 AI Hub（记忆、对话与计划、CoopBridge 桥接）
├─ protocol/                   # CoopBridge/v1 与 memory-provider/v1 JSON Schema
├─ sdk/                        # 零依赖 Python SDK 与 MCP stdio Server
├─ webui/                      # 本机 Web 控制台与语音连麦守护进程
├─ examples/                   # SQLite 外部记忆参考服务与单测
├─ scripts/                    # 玩家发布包构建脚本
├─ docs/                       # 架构、开发者、记忆协议与游戏指南
├─ llms.txt                    # AI Agent 一页式接入说明
└─ mcp.example.json            # MCP 客户端配置模板
```

- [多游戏架构与新游戏接入清单](docs/architecture.md)
- [开发者文档（HTTP 接口、源码编译与打包）](docs/developers.md)
- [可插拔记忆协议说明](docs/pluggable-memory.md)
- [星露谷适配器使用说明](docs/stardew-coop-guide.md)
- [饥荒联机版适配器使用说明](docs/dst-coop-guide.md)
- [我的世界适配器使用说明](docs/minecraft-coop-guide.md)

运行测试：

```bash
python -m unittest discover -s hub -v
python -m unittest discover -s webui -v
python -m unittest discover -s sdk -v
python -m unittest discover -s examples/memory-provider-python -v
node --test adapters/minecraft/tests/*.test.js

DOTNET_ROLL_FORWARD=Major dotnet run --project adapters/stardew-valley/tests/Together.DomainChecks.csproj -- --coop
```

## 开源协议

本项目代码采用 [MIT License](LICENSE)。

## 社区

本开源项目已链接并认可 [LINUX DO](https://linux.do/) 社区。
