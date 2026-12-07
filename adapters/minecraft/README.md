# Minecraft (Java Edition) adapter · v0.2.0

Game Sidekick joins a LAN world or a dedicated Java server as one to three Mineflayer players. No client or server mods are required. Use a server you control, with distinct bot names and room for the extra players. Bedrock Edition is not supported.

From the repository root, install with Node.js 20.12 or newer:

- Windows: `adapters\minecraft\installer\install.bat` (or run `install.ps1 -NonInteractive` from that directory).
- macOS/Linux: `bash adapters/minecraft/installer/install.sh` (add `--non-interactive` to skip prompts).
- In the release ZIP, run the same installers at the archive root. Press Enter at the API key prompt to play offline.

In Java Edition, open the world to LAN and use the port shown in chat, or use the dedicated server's configured port (usually 25565). Start the adapter with the same host and port you'd use to join the server:

~~~bash
node adapters/minecraft/src/cli.js --host 127.0.0.1 --port 25565 --bots XiaoMai,XiaoShi --owner YourPlayer
~~~

The release also provides `start-minecraft-sidekick.bat` and `bash start-minecraft-sidekick.sh` with the same flags. The server version is auto-detected; use `--version` for a specific supported version if detection fails. The default `--auth offline` is for trusted worlds that accept offline logins. For servers that verify accounts, use `--auth microsoft` with a separate authorized Java account for each bot. Set `--owner` to restrict in-game commands to that username and give the bots a player to follow. Omit `--owner` (or pass `--autonomous`) to let 2–3 bots start directly in `free` autonomous co-play mode—splitting wood gathering, crafting basic tools, mining, and chest storage with a single rate-limited banter coordinator (`--banter-interval <sec>`, default `60`; `--no-banter` to disable) capped at one initiator + one responder per interval.

Try `!ai status`, `!ai XiaoMai chop 3`, or `小石，合成 火把 8` in game chat. Use `!ai` or name addressing on vanilla servers; `/ai` works only if the server delivers it to the bots as chat. Unaddressed game commands go to the first connected bot. WebUI and MCP commands should name a bot when several are online.

| Permission | Default | Actions |
| --- | --- | --- |
| `gather` | On | Chop trees and pick up drops |
| `follow` | On | Follow the configured owner |
| `sleep` | On | Look for a nearby bed at night or during thunder |
| `mine` | On | Mine stone and ores |
| `craft` | On | Craft requested supplies |
| `store` | On | Deposit items in nearby chests |
| `combat` | Off | Fight nearby hostile mobs |
| `build` | Off | Place torches, crafting tables, or chests |

Offline mode still runs game routines and reports live health, hunger, and inventory. For conversation, optionally set `DEEPSEEK_API_KEY` or `OPENAI_API_KEY` in `~/.game-sidekick/minecraft/.env`. Set the matching `*_BASE_URL` as needed (HTTPS for remote hosts, plain HTTP for loopback), and set `Model` / `ModelApiMode` in `config.json` or use `OPENAI_MODEL` / `OPENAI_API_MODE` in the environment. The API modes are `chat_completions` and `responses`. Restart the adapter after editing startup settings. Remembered notes are stored locally; the optional `memory-provider/v1` service can be configured with `CoopMemoryProvider: "hybrid"` and `CoopMemoryEndpoint`.

The bot process runs independently of clients. With Python 3.10+, open the optional local console with `python webui/server.py --game minecraft --open` (or the release's `start-webui` launcher). Copy the MCP configuration from the console, or use `sdk/mcp/server.py` with `SIDEKICK_CONNECTION` pointing to `~/.game-sidekick/minecraft-sidekick.json`. This registration file contains the loopback bridge URL and its bearer token.

To uninstall, stop the adapter with Ctrl+C and run `uninstall.bat`, `uninstall.ps1`, or `bash uninstall.sh` from the installer directory (or the release root). This removes registration and optionally the adapter's config and memory. Non-interactive mode keeps config unless you also pass `-Purge` or `--purge`. You can then delete the extracted release. Minecraft worlds and saves are unaffected.

For development, run `node --test adapters/minecraft/tests/*.test.js` without installing dependencies. After installing, start a separate offline-mode Java test server on port 55926 and run `node adapters/minecraft/scripts/verify-live.mjs`. The verifier starts two real bots, checks the bridge, and removes its temporary registration when done.
