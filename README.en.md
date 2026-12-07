<div align="center">

[简体中文](README.md) | English

# Game Sidekick

**An open-source framework and open protocol suite for native multiplayer co-op AI companions.**

Multi-Game Adapters · `CoopBridge/v1` Protocol · Pluggable Memory · Zero-Dep MCP / SDK / WebUI

[![Release](https://img.shields.io/github/v/release/dy0000/game-sidekick)](https://github.com/dy0000/game-sidekick/releases)
[![CI](https://github.com/dy0000/game-sidekick/actions/workflows/ci.yml/badge.svg)](https://github.com/dy0000/game-sidekick/actions/workflows/ci.yml)
[![Protocol](https://img.shields.io/badge/Protocol-CoopBridge%2Fv1-2E8B57)](protocol/coop-bridge-v1.schema.json)
[![MCP](https://img.shields.io/badge/MCP-8%20Tools-7437B8)](sdk/mcp/server.py)
[![License](https://img.shields.io/badge/License-MIT-blue)](LICENSE)

[Supported Games](#supported-games) · [Quick Start](#quick-start) · [Connect Your AI](#connect-your-ai) · [Architecture](#architecture) · [Development & Docs](#development--docs) · [Website](https://sidekick.kotenbujp.com/)

</div>

**Game Sidekick** is an open-source framework for native multiplayer co-op AI companions. Through lightweight per-game adapters, AI companions join co-op sessions as real native players — collaborating, chatting in-game, and remembering promises across sessions.

Game engines and AI orchestration are decoupled via two open loopback protocols (`CoopBridge/v1` and `memory-provider/v1`): no screen scraping, OCR, or simulated input. Companions run offline with a built-in rule engine when no API key is set, and connect cleanly to any LLM, external memory service, or MCP client when enabled.

![Stardew Valley adapter demo](docs/media/demo-3ai-farm.gif)

*First stable adapter (Stardew Valley): AI companions working together in a native co-op session and chatting in the in-game chat box.*

## Capabilities

| Capability | Details |
| --- | --- |
| Multi-Game Adapters | Unified `CoopBridge/v1` protocol decouples games from AI; new games only need a thin adapter to reuse the WebUI, voice daemon, memory, SDK, and MCP server |
| Native Co-op Execution | Joins sessions via native multiplayer mechanics; actions, spending, and outcomes are verified against live engine state and idempotent receipts |
| Offline Rules + Any Model | Built-in local rule engine works with no API key; optionally connects to DeepSeek, OpenAI, SiliconFlow, local Ollama, or any OpenAI Chat / Responses endpoint |
| Host Guardrails | Granular permission matrix, daily spending caps, and safety retreats; high-risk permissions stay off by default and can be toggled live |
| Pluggable Memory | Local JSON by default, or attach SQLite, Mem0, Qdrant, or custom services over `memory-provider/v1`, strictly isolated from live game state |
| Zero-Dep Tooling | Pure Python standard library (no `pip install`): local WebUI, always-on voice daemon, Python SDK, and 8 MCP tools |

## Supported Games

| Game | Adapter | Status | Notes |
| --- | --- | --- | --- |
| **Stardew Valley** | [`adapters/stardew-valley`](adapters/stardew-valley) | Released (`v0.9.0`) | C# / SMAPI 4.5.2+ (game 1.6.15), 1–3 AI farmhands, F8 panel, cross-day memory; [install & gameplay guide (ZH)](docs/stardew-coop-guide.md) |
| **Don't Starve Together** | [`adapters/dont-starve-together`](adapters/dont-starve-together) | Released (`v0.5.1`) | Server-side Lua mod (no dual client), 1–4 AI companions with rate-limited peer banter, Master/Caves shard transfer, F8 panel & optional local Hub/WebUI; [install & gameplay guide (ZH)](docs/dst-coop-guide.md) |
| **Minecraft (Java Edition)** | [`adapters/minecraft`](adapters/minecraft) | Released (`v0.2.0`) | Mod-free Node.js / Mineflayer adapter for LAN & dedicated servers, 1–3 bots with autonomous co-play, rate-limited banter, soft-locks & native `CoopBridge/v1`; [guide (ZH)](docs/minecraft-coop-guide.md) |
| **More Co-op Games** | — | Extensible | Implement `CoopBridge/v1` for Terraria, etc.; see [architecture & checklist](docs/architecture.md) |

## Quick Start

Using the currently released **Stardew Valley adapter** (requires Stardew Valley 1.6.15, Windows with 8 GB+ RAM recommended; shell scripts are included for macOS/Linux):

### 1. Download & Install

Download and extract the latest archive from [Releases](https://github.com/dy0000/game-sidekick/releases) or the [website](https://sidekick.kotenbujp.com/):
- No SMAPI yet: pick **Full (with SMAPI)** to install official SMAPI 4.5.2 automatically.
- SMAPI 4.5.2+ already installed: pick **Light** (~2 MB).

Close the game and run `install.bat` (or `bash install.sh` on macOS/Linux). Press Enter when asked for an API key to start with offline rules.

### 2. Host Co-op

Launch via SMAPI and open a co-op save with at least 1 empty cabin ("Co-op > Host"). The first AI companion joins automatically. Press **`F8`** in-game to manage permissions, spending caps, or summon additional companions.

### 3. (Optional) WebUI & Voice

With [Python 3](https://www.python.org/downloads/) installed (no `pip install` needed):
- Run `start-webui.bat` (`bash start-webui.sh`): opens `http://127.0.0.1:6199` for models, personas, memories, and live control.
- Run `start-voice.bat` (`bash start-voice.sh`): background voice daemon with **`F9`** push-to-talk or hands-free mode.

See [docs/stardew-coop-guide.md](docs/stardew-coop-guide.md) for full gameplay controls, `/ai` commands, FAQ, and uninstall (`uninstall.bat` / `uninstall.sh`).

### Don't Starve Together Adapter (`v0.5.1`)

1. Download and extract `GameSidekick-DST-v0.5.1.zip` from [Releases](https://github.com/dy0000/game-sidekick/releases), then run `install.bat` (or `bash install.sh` on macOS/Linux) to install `mods/game-sidekick-dst`. API key is optional.
2. Launch Don't Starve Together and enable **`Game Sidekick · 饥荒 AI 好伙伴`** under **Server Mods**; companions spawn automatically in-world with no dual client needed.
3. Press **`F8`** for the in-game management panel or **`Y`** to chat / issue `/ai` orders; run `start-webui.bat`, `start-companion.bat`, or `start-voice.bat` for optional LLM chat and voice.

See [docs/dst-coop-guide.md](docs/dst-coop-guide.md) for full commands, Master/Caves shard relay, and uninstall.

### Minecraft Java Edition Adapter (`v0.2.0`)

1. Install [Node.js 20.12+](https://nodejs.org/), extract `GameSidekick-Minecraft-v0.2.0.zip`, and run `install.bat` (or `bash install.sh` on macOS/Linux). API key is optional.
2. Open a Minecraft Java LAN world or offline-mode local server and run `start-minecraft-sidekick.bat --host 127.0.0.1 --port <port> --owner <your_name>` (no Minecraft mods needed).
3. Chat in-game using `!ai` / partner names, or launch `start-webui.bat` / `start-voice.bat` / MCP for WebUI and external AI control.

See [docs/minecraft-coop-guide.md](docs/minecraft-coop-guide.md) and [adapters/minecraft/README.md](adapters/minecraft/README.md) for full details.

## Connect Your AI

### MCP (Zero Code)

Add [`mcp.example.json`](mcp.example.json) to any stdio MCP client (Claude Desktop, Cursor, Windsurf, AstrBot, Codex, etc.):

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

Auto-discovers `~/.game-sidekick/<game>.json` (Minecraft: `minecraft-sidekick.json`) (or `SIDEKICK_CONNECTION`) and exposes 8 tools: `sidekick_capabilities`, `sidekick_observe`, `sidekick_tools`, `sidekick_events`, `sidekick_advise`, `sidekick_chat`, `sidekick_control`, and `sidekick_receipt`.

Hand [`llms.txt`](llms.txt) directly to any AI assistant for a one-page integration guide and safety rules.

### Python SDK

```python
from sdk.python.game_sidekick import SidekickClient

client = SidekickClient.auto_discover()
state = client.observe()
client.advise("Water crops first, then fish at the river")
client.chat("What did you do yesterday?")
```

### Pluggable Memory (`memory-provider/v1`)

See [`examples/memory-provider-python`](examples/memory-provider-python) (zero-dep SQLite reference server) and [docs/pluggable-memory.md](docs/pluggable-memory.md) to connect your own memory backend.

## Architecture

```mermaid
flowchart TB
    subgraph Clients["External AI / Control Surfaces (Optional)"]
        MCP["Claude / Cursor / AstrBot / Codex<br/>(MCP stdio)"]
        SDK["Python SDK / Custom Agents"]
        WebUI["Local WebUI & Voice Daemon<br/>(127.0.0.1:6199)"]
        MemSvc["External Memory (memory-provider/v1)<br/>SQLite / Mem0 / Qdrant"]
    end

    subgraph Protocols["Open Local Protocols (127.0.0.1 + Bearer Token)"]
        CB["CoopBridge/v1<br/>observe · tools · control · receipts · chat · events"]
        MP["memory-provider/v1<br/>note · recall · resolve · forget"]
    end

    subgraph Adapters["Game Adapters (Native Execution · Guardrails · Offline Rules)"]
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

The DST Lua mod syncs to the local Hub, hosted by WebUI by default. To run just the backend, run `python -m hub --game dont-starve-together` from the repository or extracted release root.

## Development & Docs

```text
game-sidekick/
├─ adapters/stardew-valley/    # Stardew Valley adapter (mods, installers, tests, live scripts)
├─ adapters/dont-starve-together/ # Don't Starve Together adapter (Lua server mod & installers)
├─ adapters/minecraft/         # Minecraft Java adapter (Mineflayer, CoopBridge/v1, tests & installers)
├─ hub/                        # Shared local AI Hub (memory, LLM brain, CoopBridge push bridge)
├─ protocol/                   # CoopBridge/v1 and memory-provider/v1 JSON schemas
├─ sdk/                        # Zero-dependency Python SDK & MCP stdio server
├─ webui/                      # Local web console & voice daemon
├─ examples/                   # Reference SQLite memory provider & tests
├─ scripts/                    # Player release packager
├─ docs/                       # Architecture, developer, memory & game guides
├─ llms.txt                    # One-page AI agent integration guide
└─ mcp.example.json            # MCP client config template
```

- [Multi-Game Architecture & Adapter Checklist (ZH)](docs/architecture.md)
- [Developer Guide: HTTP API, Build & Packaging (ZH)](docs/developers.md)
- [Pluggable Memory Protocol (ZH)](docs/pluggable-memory.md)
- [Stardew Valley Adapter Guide (ZH)](docs/stardew-coop-guide.md)
- [Don't Starve Together Adapter Guide (ZH)](docs/dst-coop-guide.md)
- [Minecraft Java Adapter Guide (ZH)](docs/minecraft-coop-guide.md)

Run tests:

```bash
python -m unittest discover -s hub -v
python -m unittest discover -s webui -v
python -m unittest discover -s sdk -v
python -m unittest discover -s examples/memory-provider-python -v
node --test adapters/minecraft/tests/*.test.js

DOTNET_ROLL_FORWARD=Major dotnet run --project adapters/stardew-valley/tests/Together.DomainChecks.csproj -- --coop
```

## License

This project is licensed under the [MIT License](LICENSE).

## Community

This open-source project is linked with and recognizes the [LINUX DO](https://linux.do/) community.
